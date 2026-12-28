import { api, type ApiClient } from "@/lib/api/client";
import type {
  CreateServerRequest,
  Discovery,
  DockerContainer,
  DockerImage,
  DockerNetwork,
  DockerVolume,
  Job,
  JoinToken,
  JoinTokenSummary,
  LatestMetrics,
  MetricResolution,
  MetricSeries,
  PlacementKind,
  PlacementSuggestion,
  PruneRequest,
  ResourceEvent,
  Server,
  ServerCapacity,
  ServerHealth,
  ServerPage,
  CoolifyRemoval,
  PortTakeover,
  PreparedTakeover,
  ProxyPorts,
  SetProxyPortsRequest,
  UpdateServerRequest,
} from "./types";

type Signal = { signal?: AbortSignal };

export type ListServersQuery = {
  limit?: number;
  cursor?: string;
  sort?: string;
  lifecycle?: string;
  transport?: string;
  q?: string;
};

export type MetricsQuery = {
  from?: string;
  to?: string;
  resolution?: MetricResolution;
  containerId?: string;
  maxPoints?: number;
};

/** Typed wrapper over `/api/v1/servers/**` and `/api/v1/jobs/{id}`. Paths follow the OpenAPI document. */
export function createServersApi(client: ApiClient) {
  const base = (id: string) => `/servers/${encodeURIComponent(id)}`;
  return {
    list: (q: ListServersQuery = {}, o: Signal = {}) =>
      client.get<ServerPage>("/servers", {
        query: { limit: q.limit, cursor: q.cursor, sort: q.sort, lifecycle: q.lifecycle, transport: q.transport, q: q.q },
        signal: o.signal,
      }),
    get: (id: string, o: Signal = {}) => client.get<Server>(base(id), o),
    create: (body: CreateServerRequest) => client.post<Server>("/servers", body),
    update: (id: string, body: UpdateServerRequest) => client.patch<Server>(base(id), body),
    /** Needs the exact server name as `?confirm=` (428 otherwise). */
    remove: (id: string, confirm: string) => client.delete<void>(base(id), { query: { confirm } }),

    createJoinToken: (id: string, ttlMinutes?: number) =>
      client.post<JoinToken>(`${base(id)}/join-tokens`, ttlMinutes ? { ttlMinutes } : {}),
    listJoinTokens: (id: string, o: Signal = {}) => client.get<JoinTokenSummary[]>(`${base(id)}/join-tokens`, o),
    revokeJoinToken: (id: string, tokenId: string) =>
      client.delete<void>(`${base(id)}/join-tokens/${encodeURIComponent(tokenId)}`),
    resetAgent: (id: string, confirm: string) => client.post<void>(`${base(id)}/agent/reset`, undefined, { query: { confirm } }),

    status: (id: string, o: Signal = {}) => client.get<ServerHealth>(`${base(id)}/status`, o),
    events: (id: string, limit = 50, o: Signal = {}) =>
      client.get<ResourceEvent[]>(`${base(id)}/events`, { query: { limit }, signal: o.signal }),
    latestMetrics: (id: string, o: Signal = {}) => client.get<LatestMetrics>(`${base(id)}/metrics/latest`, o),
    metrics: (id: string, q: MetricsQuery = {}, o: Signal = {}) =>
      client.get<MetricSeries>(`${base(id)}/metrics`, { query: { ...q }, signal: o.signal }),
    discovery: (id: string, o: Signal = {}) => client.get<Discovery>(`${base(id)}/discovery`, o),

    containers: (id: string, all = true, o: Signal = {}) =>
      client.get<DockerContainer[]>(`${base(id)}/docker/containers`, { query: { all }, signal: o.signal }),
    images: (id: string, o: Signal = {}) => client.get<DockerImage[]>(`${base(id)}/docker/images`, o),
    volumes: (id: string, o: Signal = {}) => client.get<DockerVolume[]>(`${base(id)}/docker/volumes`, o),
    networks: (id: string, o: Signal = {}) => client.get<DockerNetwork[]>(`${base(id)}/docker/networks`, o),

    /** `confirm` (the server name) is required by the API when `body.volumes` is true. */
    prune: (id: string, body: PruneRequest, confirm?: string) =>
      client.post<Job>(`${base(id)}/maintenance/prune`, body, { query: { confirm } }),
    refreshDiscovery: (id: string) => client.post<Job>(`${base(id)}/maintenance/refresh-discovery`),
    /** Replaces the agent binary with the newest release's (a job; the agent rolls back by itself if the new one does not reconnect). */
    updateAgent: (id: string) => client.post<Job>(`${base(id)}/agent/update`),

    /** Moves the server's proxy to other host ports: applied on the server first, saved only when it worked. */
    /** Taking ports 80 and 443 over from Coolify's proxy, and giving them back (ADR 0021). */
    takeover: {
      get: (id: string, o: Signal = {}) => client.get<PortTakeover>(`${base(id)}/proxy/takeover`, o),
      prepare: (id: string) => client.post<PreparedTakeover>(`${base(id)}/proxy/takeover/prepare`, {}),
      start: (id: string, leaveSites = false) => client.post<Job>(`${base(id)}/proxy/takeover`, { leaveSites }),
      revert: (id: string) => client.post<Job>(`${base(id)}/proxy/takeover/revert`, {}),
    },
    /** Taking Coolify off the server, in three steps (ADR 0022). Each needs the server's name as confirmation. */
    coolify: {
      get: (id: string, o: Signal = {}) => client.get<CoolifyRemoval>(`${base(id)}/coolify`, o),
      remove: (id: string, confirm: string, discard: string[]) => client.post<Job>(`${base(id)}/coolify/remove`, { discard }, { query: { confirm } }),
      removeVolumes: (id: string, confirm: string, volumes: string[]) => client.post<Job>(`${base(id)}/coolify/volumes/remove`, { volumes }, { query: { confirm } }),
      removeArchives: (id: string, confirm: string) => client.post<Job>(`${base(id)}/coolify/archives/remove`, {}, { query: { confirm } }),
    },
    setProxyPorts: (id: string, body: SetProxyPortsRequest) => client.put<ProxyPorts>(`${base(id)}/proxy/ports`, body),

    /** Cores, memory and disk of every server, what is reserved on it and how much is left. */
    capacity: (o: Signal = {}) => client.get<ServerCapacity[]>("/servers/capacity", o),
    /**
     * Which server a new workload would be placed on, and why. Give `workloadId` instead of `kind` to judge an existing workload (the
     * server it is on does not count its own reservation).
     */
    suggest: (q: { kind?: PlacementKind; cpu?: number; memory?: number; workloadId?: string }, o: Signal = {}) =>
      client.get<PlacementSuggestion>("/placement/suggest", { query: { kind: q.kind, cpu: q.cpu, memory: q.memory, workloadId: q.workloadId }, signal: o.signal }),

    job: (jobId: string, o: Signal = {}) => client.get<Job>(`/jobs/${encodeURIComponent(jobId)}`, o),
  };
}

export type ServersApi = ReturnType<typeof createServersApi>;

export const serversApi: ServersApi = createServersApi(api);
