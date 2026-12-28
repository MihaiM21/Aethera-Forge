import { api, type ApiClient } from "@/lib/api/client";
import type {
  Application,
  ApplicationSummary,
  ApiToken,
  AuditEvent,
  BuildDetectResponse,
  CoolifyImport,
  CoolifyImportRequest,
  CoolifyPreview,
  Handover,
  CreateApplicationRequest,
  ComposeInspect,
  CreateDomainRequest,
  DnsProviderOption,
  UpdateDomainRequest,
  CreateEnvVarRequest,
  CreateProjectRequest,
  CreateRegistryRequest,
  CreateSecretRequest,
  CreateServiceRequest,
  CreateUserRequest,
  CreateVolumeRequest,
  CreatedApiToken,
  DeadManSwitch,
  DeadManSwitchTest,
  Deployment,
  DeploymentListItem,
  DeploymentLogPage,
  DoctorResponse,
  Domain,
  EnvVar,
  Environment,
  ExportRecoveryKitRequest,
  GitCredential,
  GitHubManifest,
  GitHubRepository,
  Job,
  Maintenance,
  MaintenanceReport,
  MasterKeyConfirmation,
  MoveWorkloadResponse,
  OrganizationRole,
  Page,
  Project,
  ProjectFromTemplate,
  ProjectTemplate,
  Registry,
  RegistryTestResult,
  ResilienceOverview,
  RuntimeLogs,
  Secret,
  SharedVariable,
  Service,
  ServiceSummary,
  ServiceTemplate,
  SystemVersion,
  HttpPort,
  LocalServer,
  ProxySettings,
  ProxySettingsUpdated,
  UpdateApplicationRequest,
  UpdateChannel,
  UpdateDeadManSwitchRequest,
  UpdateProxySettingsRequest,
  UpdateServiceRequest,
  UpdaterState,
  User,
  Volume,
  Webhook,
  WebhookDelivery,
  WebhookSetupRequest,
  WorkloadKind,
} from "./types";

type Signal = { signal?: AbortSignal };

export type ListQuery = { limit?: number; cursor?: string; sort?: string; q?: string };
export type ApplicationsQuery = ListQuery & { projectId?: string; environmentId?: string; serverId?: string; status?: string; sourceKind?: string };
export type ServicesQuery = ListQuery & { projectId?: string; environmentId?: string; serverId?: string; status?: string; templateKey?: string };
export type DeploymentsQuery = ListQuery & { status?: string; applicationId?: string; serverId?: string; trigger?: string };
export type DomainsQuery = ListQuery & { workloadId?: string; serverId?: string; dnsStatus?: string };
export type SecretsQuery = ListQuery & { projectId?: string; environmentId?: string; workloadId?: string; scope?: string };
export type AuditQuery = { limit?: number; cursor?: string; action?: string; resourceType?: string; resourceId?: string; actorType?: string; from?: string; to?: string };

const enc = encodeURIComponent;
const paged = (q: ListQuery) => ({ limit: q.limit, cursor: q.cursor, sort: q.sort, q: q.q });

/**
 * Typed wrapper over the project, application, deployment, service and ops endpoints. Paths follow the OpenAPI
 * document; the UI has no behaviour the API lacks.
 */
export function createResourcesApi(client: ApiClient) {
  const workload = (kind: "applications" | "services", id: string) => `/${kind}/${enc(id)}`;
  return {
    projects: {
      list: (q: ListQuery = {}, o: Signal = {}) => client.get<Page<Project>>("/projects", { query: paged(q), signal: o.signal }),
      get: (id: string, o: Signal = {}) => client.get<Project>(`/projects/${enc(id)}`, o),
      create: (body: CreateProjectRequest) => client.post<Project>("/projects", body),
      update: (id: string, body: { name?: string; description?: string | null }) => client.patch<Project>(`/projects/${enc(id)}`, body),
      remove: (id: string, confirm: string, cascade = false) => client.delete<void>(`/projects/${enc(id)}`, { query: { confirm, cascade: cascade || undefined } }),
      templates: (o: Signal = {}) => client.get<ProjectTemplate[]>("/project-templates", o),
      fromTemplate: (body: { templateKey: string; name: string; slug?: string; description?: string; serverId?: string }) =>
        client.post<ProjectFromTemplate>("/projects/from-template", body),
      environments: (id: string, o: Signal = {}) => client.get<Page<Environment>>(`/projects/${enc(id)}/environments`, o),
      createEnvironment: (id: string, body: { name: string; slug?: string; isProduction?: boolean }) =>
        client.post<Environment>(`/projects/${enc(id)}/environments`, body),
    },

    /** Variables of a project or of one environment, referred to as `{{project.KEY}}` or `{{environment.KEY}}`. */
    sharedVariables: {
      list: (scope: "projects" | "environments", id: string, o: Signal = {}) =>
        client.get<Page<SharedVariable>>(`/${scope}/${enc(id)}/variables`, { query: { limit: 100 }, signal: o.signal }),
      create: (scope: "projects" | "environments", id: string, body: { key: string; value?: string; secretId?: string }) =>
        client.post<SharedVariable>(`/${scope}/${enc(id)}/variables`, body),
      remove: (scope: "projects" | "environments", id: string, variableId: string) => client.delete<void>(`/${scope}/${enc(id)}/variables/${enc(variableId)}`),
    },

    applications: {
      list: (q: ApplicationsQuery = {}, o: Signal = {}) =>
        client.get<Page<ApplicationSummary>>("/applications", {
          query: { ...paged(q), projectId: q.projectId, environmentId: q.environmentId, serverId: q.serverId, status: q.status, sourceKind: q.sourceKind },
          signal: o.signal,
        }),
      get: (id: string, o: Signal = {}) => client.get<Application>(workload("applications", id), o),
      create: (body: CreateApplicationRequest) => client.post<Application>("/applications", body),
      update: (id: string, body: UpdateApplicationRequest) => client.patch<Application>(workload("applications", id), body),
      remove: (id: string, confirm: string) => client.delete<void>(workload("applications", id), { query: { confirm } }),
      deploy: (id: string) => client.post<Deployment>(`${workload("applications", id)}/deployments`, {}),
      /** Reads the compose file on the application's server: its services and ports (a service picker for domains). */
      composeInspect: (id: string) => client.post<ComposeInspect>(`${workload("applications", id)}/compose/inspect`),
      redeploy: (id: string) => client.post<Deployment>(`${workload("applications", id)}/redeploy`),
      /** Moves the application to another server (a deployment there, then the old containers go). Volumes stay: `confirm` is needed when it has some. */
      move: (id: string, serverId: string, confirm = false) => client.post<MoveWorkloadResponse>(`${workload("applications", id)}/move`, { serverId, confirm }),
      lifecycle: (id: string, action: "start" | "stop" | "restart") => client.post<Job>(`${workload("applications", id)}/${action}`),
      deployments: (id: string, q: { limit?: number; cursor?: string; status?: string } = {}, o: Signal = {}) =>
        client.get<Page<Deployment>>(`${workload("applications", id)}/deployments`, {
          query: { limit: q.limit, cursor: q.cursor, status: q.status },
          signal: o.signal,
        }),
      logs: (id: string, q: { tail?: number; since?: string } = {}, o: Signal = {}) =>
        client.get<RuntimeLogs>(`${workload("applications", id)}/logs`, { query: { tail: q.tail, since: q.since }, signal: o.signal }),
      webhook: (id: string, o: Signal = {}) => client.get<Webhook>(`${workload("applications", id)}/webhook`, o),
      setWebhook: (id: string, body: WebhookSetupRequest) => client.put<Webhook>(`${workload("applications", id)}/webhook`, body),
      removeWebhook: (id: string) => client.delete<void>(`${workload("applications", id)}/webhook`),
      webhookDeliveries: (id: string, o: Signal = {}) =>
        client.get<Page<WebhookDelivery>>(`${workload("applications", id)}/webhook/deliveries`, { query: { limit: 20 }, signal: o.signal }),
    },

    deployments: {
      list: (q: DeploymentsQuery = {}, o: Signal = {}) =>
        client.get<Page<DeploymentListItem>>("/deployments", {
          query: { limit: q.limit, cursor: q.cursor, sort: q.sort, status: q.status, applicationId: q.applicationId, serverId: q.serverId, trigger: q.trigger },
          signal: o.signal,
        }),
      get: (id: string, o: Signal = {}) => client.get<Deployment>(`/deployments/${enc(id)}`, o),
      rollback: (id: string) => client.post<Deployment>(`/deployments/${enc(id)}/rollback`),
      logs: (id: string, q: { source?: "build" | "deploy"; fromSequence?: number; limit?: number } = {}, o: Signal = {}) =>
        client.get<DeploymentLogPage>(`/deployments/${enc(id)}/logs`, { query: { source: q.source, fromSequence: q.fromSequence, limit: q.limit }, signal: o.signal }),
      /** Same-origin URL of the whole log as a text download. */
      logDownloadUrl: (id: string, source: "build" | "deploy") => `/api/v1/deployments/${enc(id)}/logs?download=true&source=${source}`,
    },

    envVars: {
      list: (kind: "applications" | "services", id: string, o: Signal = {}) =>
        client.get<Page<EnvVar>>(`${workload(kind, id)}/env-vars`, { query: { limit: 200, sort: "key" }, signal: o.signal }),
      create: (kind: "applications" | "services", id: string, body: CreateEnvVarRequest) => client.post<EnvVar>(`${workload(kind, id)}/env-vars`, body),
      update: (kind: "applications" | "services", id: string, envId: string, body: Partial<CreateEnvVarRequest>) =>
        client.patch<EnvVar>(`${workload(kind, id)}/env-vars/${enc(envId)}`, body),
      remove: (kind: "applications" | "services", id: string, envId: string) => client.delete<void>(`${workload(kind, id)}/env-vars/${enc(envId)}`),
      importDotenv: (kind: "applications" | "services", id: string, content: string, options: { overwrite?: boolean; secretKeys?: string[] } = {}) =>
        client.post<{ created: string[]; updated: string[]; skipped: string[] }>(`${workload(kind, id)}/env-vars/import`, { content, ...options }),
    },

    volumes: {
      list: (kind: "applications" | "services", id: string, o: Signal = {}) =>
        client.get<Page<Volume>>(`${workload(kind, id)}/volumes`, { query: { limit: 100 }, signal: o.signal }),
      create: (kind: "applications" | "services", id: string, body: CreateVolumeRequest) => client.post<Volume>(`${workload(kind, id)}/volumes`, body),
      remove: (id: string) => client.delete<void>(`/volumes/${enc(id)}`),
    },

    domains: {
      list: (q: DomainsQuery = {}, o: Signal = {}) =>
        client.get<Page<Domain>>("/domains", {
          query: { ...paged(q), workloadId: q.workloadId, serverId: q.serverId, dnsStatus: q.dnsStatus },
          signal: o.signal,
        }),
      create: (kind: "applications" | "services", id: string, body: CreateDomainRequest) => client.post<Domain>(`${workload(kind, id)}/domains`, body),
      update: (id: string, body: UpdateDomainRequest) => client.patch<Domain>(`/domains/${enc(id)}`, body),
      /** DNS providers for DNS-01 certificates; an empty list while the endpoint does not exist (older server). */
      dnsProviders: async (o: Signal = {}): Promise<DnsProviderOption[]> => {
        try {
          const page = await client.get<Page<DnsProviderOption>>("/dns-providers", { query: { limit: 100 }, signal: o.signal });
          return page.items;
        } catch (e) {
          if (typeof e === "object" && e !== null && (e as { status?: number }).status === 404) return [];
          throw e;
        }
      },
      remove: (id: string) => client.delete<void>(`/domains/${enc(id)}`),
      verifyDns: (id: string) => client.post<Domain>(`/domains/${enc(id)}/verify-dns`),
    },

    services: {
      templates: (o: Signal = {}) => client.get<ServiceTemplate[]>("/service-templates", o),
      list: (q: ServicesQuery = {}, o: Signal = {}) =>
        client.get<Page<ServiceSummary>>("/services", {
          query: { ...paged(q), projectId: q.projectId, environmentId: q.environmentId, serverId: q.serverId, status: q.status, templateKey: q.templateKey },
          signal: o.signal,
        }),
      get: (id: string, o: Signal = {}) => client.get<Service>(workload("services", id), o),
      create: (body: CreateServiceRequest) => client.post<Service>("/services", body),
      update: (id: string, body: UpdateServiceRequest) => client.patch<Service>(workload("services", id), body),
      remove: (id: string, confirm: string) => client.delete<void>(workload("services", id), { query: { confirm } }),
      deploy: (id: string) => client.post<Deployment>(`${workload("services", id)}/deployments`, {}),
      /** Moves the service to another server (a deployment there, then the old containers go). Volumes stay: `confirm` is needed when it has some. */
      move: (id: string, serverId: string, confirm = false) => client.post<MoveWorkloadResponse>(`${workload("services", id)}/move`, { serverId, confirm }),
      lifecycle: (id: string, action: "start" | "stop" | "restart") => client.post<Job>(`${workload("services", id)}/${action}`),
      deployments: (id: string, o: Signal = {}) =>
        client.get<Page<Deployment>>(`${workload("services", id)}/deployments`, { query: { limit: 30 }, signal: o.signal }),
      logs: (id: string, q: { tail?: number; since?: string } = {}, o: Signal = {}) =>
        client.get<RuntimeLogs>(`${workload("services", id)}/logs`, { query: { tail: q.tail, since: q.since }, signal: o.signal }),
    },

    secrets: {
      list: (q: SecretsQuery = {}, o: Signal = {}) =>
        client.get<Page<Secret>>("/secrets", {
          query: { ...paged(q), projectId: q.projectId, environmentId: q.environmentId, workloadId: q.workloadId, scope: q.scope },
          signal: o.signal,
        }),
      create: (body: CreateSecretRequest) => client.post<Secret>("/secrets", body),
      update: (id: string, body: { name?: string; description?: string | null }) => client.patch<Secret>(`/secrets/${enc(id)}`, body),
      rotate: (id: string, value: string) => client.post<Secret>(`/secrets/${enc(id)}/rotate`, { value }),
      reveal: (id: string) => client.post<{ id: string; name: string; version: number | string | null; value: string }>(`/secrets/${enc(id)}/reveal`),
      remove: (id: string) => client.delete<void>(`/secrets/${enc(id)}`),
    },

    registries: {
      list: (q: ListQuery = {}, o: Signal = {}) => client.get<Page<Registry>>("/registries", { query: paged(q), signal: o.signal }),
      create: (body: CreateRegistryRequest) => client.post<Registry>("/registries", body),
      update: (id: string, body: Partial<CreateRegistryRequest>) => client.patch<Registry>(`/registries/${enc(id)}`, body),
      /** Needs the registry name as `?confirm=`; 409 `registry.in_use` while it is a server's build registry. */
      remove: (id: string, confirm: string) => client.delete<void>(`/registries/${enc(id)}`, { query: { confirm } }),
      /** The control plane calls the registry's v2 API with the stored credentials: result is ok, unauthorized or unreachable. */
      test: (id: string) => client.post<RegistryTestResult>(`/registries/${enc(id)}/test`),
    },

    /** Where the visitors of an application imported from Coolify go, and moving them (administrators). */
    handover: {
      get: (kind: WorkloadKind, id: string, o: Signal = {}) => client.get<Handover>(`${workload(kind, id)}/handover`, o),
      switch: (kind: WorkloadKind, id: string, body: { leaveData?: boolean; copyData?: boolean; publishPorts?: boolean } = {}) =>
        client.post<Job>(`${workload(kind, id)}/handover/switch`, body),
      revert: (kind: WorkloadKind, id: string) => client.post<Job>(`${workload(kind, id)}/handover/revert`, {}),
    },
    imports: {
      previewCoolify: (body: { url: string; token: string }) => client.post<CoolifyPreview>("/imports/coolify/preview", body),
      fromCoolify: (body: CoolifyImportRequest) => client.post<CoolifyImport>("/imports/coolify", body),
    },
    gitCredentials: {
      list: (o: Signal = {}) => client.get<Page<GitCredential>>("/git-credentials", o),
      create: (body: { name: string; kind: "token" | "deployKey" | "basicAuth"; provider?: string; host?: string; username?: string; value: string; publicKey?: string }) =>
        client.post<GitCredential>("/git-credentials", body),
      /** A GitHub App: post the returned manifest to GitHub, then complete with what GitHub sends back. */
      startGitHubApp: (body: { name?: string; organization?: string }) => client.post<GitHubManifest>("/git-credentials/github-app/manifest", body),
      completeGitHubApp: (body: { code: string; state: string }) => client.post<GitCredential>("/git-credentials/github-app", body),
      /** Asks GitHub where the app is installed. */
      refreshInstallation: (id: string) => client.post<GitCredential>(`/git-credentials/${enc(id)}/github-app/installation`),
      repositories: (id: string, o: Signal = {}) => client.get<{ items: GitHubRepository[] }>(`/git-credentials/${enc(id)}/repositories`, o),
      /** The only server the credential is used for. */
      setHost: (id: string, host: string) => client.patch<GitCredential>(`/git-credentials/${enc(id)}`, { host }),
      /** Needs the credential name as `?confirm=`; 409 `git_credential.in_use` while an application uses it. */
      remove: (id: string, confirm: string) => client.delete<void>(`/git-credentials/${enc(id)}`, { query: { confirm } }),
    },

    account: {
      changePassword: (currentPassword: string, newPassword: string, revokeApiTokens = false) =>
        client.post<void>("/auth/password", { currentPassword, newPassword, revokeApiTokens }),
    },

    users: {
      list: (o: Signal = {}) => client.get<Page<User>>("/users", { query: { limit: 100 }, signal: o.signal }),
      create: (body: CreateUserRequest) => client.post<User>("/users", body),
      setRole: (id: string, role: OrganizationRole) => client.put<User>(`/users/${enc(id)}/role`, { role }),
      update: (id: string, body: { displayName?: string; isActive?: boolean }) => client.patch<User>(`/users/${enc(id)}`, body),
      remove: (id: string) => client.delete<void>(`/users/${enc(id)}`),
    },

    tokens: {
      list: (o: Signal = {}) => client.get<Page<ApiToken>>("/api-tokens", { query: { limit: 100 }, signal: o.signal }),
      create: (body: { name: string; scopes?: string[]; expiresAt?: string }) => client.post<CreatedApiToken>("/api-tokens", body),
      revoke: (id: string) => client.delete<void>(`/api-tokens/${enc(id)}`),
    },

    audit: {
      list: (q: AuditQuery = {}, o: Signal = {}) =>
        client.get<Page<AuditEvent>>("/audit-log", {
          query: { limit: q.limit, cursor: q.cursor, action: q.action, resourceType: q.resourceType, resourceId: q.resourceId, actorType: q.actorType, from: q.from, to: q.to },
          signal: o.signal,
        }),
    },

    system: {
      version: (o: Signal = {}) => client.get<SystemVersion>("/system/version", o),
      /** Looks for a new release now (administrators). */
      checkVersion: () => client.post<SystemVersion>("/system/version/check"),
      /** Hands the update to the updater container; the API restarts, so poll `version` until it answers again. */
      startUpdate: () => client.post<UpdaterState>("/system/update", {}),
      /** Whether the machine the control plane runs on is a deployment server yet. */
      localServer: (o: Signal = {}) => client.get<LocalServer>("/system/local-server", o),
      /** Makes this machine a deployment server: creates it and has the updater container start its agent. Poll `localServer`. */
      enableLocalServer: () => client.post<LocalServer>("/system/local-server", {}),
      /** The host port of the UI and the state of the last change (administrators). */
      httpPort: (o: Signal = {}) => client.get<HttpPort>("/system/http-port", o),
      /** Has the updater move the UI to another port; the API restarts and then answers there. */
      setHttpPort: (port: number) => client.put<HttpPort>("/system/http-port", { port }),
      maintenance: (o: Signal = {}) => client.get<Maintenance>("/system/maintenance", o),
      runMaintenance: () => client.post<MaintenanceReport>("/system/maintenance/run"),
      /** The Let's Encrypt account and the domain of the Aethera UI (administrators). */
      proxySettings: (o: Signal = {}) => client.get<ProxySettings>("/system/proxy-settings", o),
      /** Saves them and applies them to the dashboard server's proxy at once. */
      updateProxySettings: (body: UpdateProxySettingsRequest) => client.put<ProxySettingsUpdated>("/system/proxy-settings", body),
      /** Active release channel (`stable` or `prerelease`). */
      updateChannel: (o: Signal = {}) => client.get<UpdateChannel>("/system/update-channel", o),
      /** Switches the release channel and checks immediately (administrators). */
      setUpdateChannel: (channel: "stable" | "prerelease") => client.put<UpdateChannel>("/system/update-channel", { channel }),
      /** Resilience and disaster-recovery readiness overview (administrators). */
      resilience: (o: Signal = {}) => client.get<ResilienceOverview>("/system/resilience", o),
      /** Records that an administrator verified an off-host copy of the current master key version. */
      confirmMasterKey: () => client.post<MasterKeyConfirmation>("/system/master-key/confirm", {}),
      /** Exports an encrypted ARK1 recovery kit (binary blob; passphrase is never logged). */
      exportRecoveryKit: (body: ExportRecoveryKitRequest) => client.postBlob("/system/recovery-kit", body),
      /** Enqueues a restore verification drill against the newest succeeded off-site control-plane backup. */
      verifyBackupPolicy: () => client.post<Job>("/system/backup-policy/verify", {}),
      /** Dead-man's switch configuration and last heartbeat status (the secret URL is never returned). */
      deadManSwitch: (o: Signal = {}) => client.get<DeadManSwitch>("/system/dead-man-switch", o),
      /** Updates dead-man's switch configuration (administrators). */
      updateDeadManSwitch: (body: UpdateDeadManSwitchRequest) => client.put<DeadManSwitch>("/system/dead-man-switch", body),
      /** Sends one dead-man's switch heartbeat now. */
      testDeadManSwitch: () => client.post<DeadManSwitchTest>("/system/dead-man-switch/test", {}),
      /** Runs host and control-plane diagnostics (`aethera doctor`). */
      doctor: (o: Signal = {}) => client.get<DoctorResponse>("/system/doctor", o),
    },

    jobs: {
      list: (q: { limit?: number; status?: string; type?: string } = {}, o: Signal = {}) =>
        client.get<Page<Job>>("/jobs", { query: { limit: q.limit, status: q.status, type: q.type }, signal: o.signal }),
      cancel: (id: string) => client.post<Job>(`/jobs/${enc(id)}/cancel`),
    },

    servers: {
      buildDetect: (serverId: string, body: { repositoryUrl: string; branch?: string; contextPath?: string; gitCredentialId?: string }) =>
        client.post<BuildDetectResponse>(`/servers/${enc(serverId)}/build-detect`, body),
    },
  };
}

export type ResourcesApi = ReturnType<typeof createResourcesApi>;

export const resourcesApi: ResourcesApi = createResourcesApi(api);
