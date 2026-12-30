# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project follows [Semantic Versioning](https://semver.org/). The release workflow publishes the section of the version being released as the release notes.

## [Unreleased]

## [0.5.0] - 2026-12-28

Move from Coolify to Aethera **on the same server**, one piece at a time, with a way back until Coolify is removed: install next to it, import, move applications and databases, take ports 80 and 443 over, remove Coolify. The [migration guide](https://github.com/MihaiM21/aethera-forge/blob/master/docs/migration-from-coolify.md) goes through it step by step.

Update with *Update to 0.5.0* in Settings or `aethera update`. Database migrations `AddServerProxyPorts`, `AddWorkloadImportSource`, `AddComposePublishPorts`, `AddWorkloadDataMove` and `AddCoolifyLeftovers`. Update the control plane and the agents together: an older agent cannot use other proxy ports, move data or take ports over.

Moving applications one by one and taking the ports over need Coolify with Caddy as its proxy. With Coolify's Traefik the applications move together at the end, with a short interruption.

### Added
- **Install next to Coolify, or any other proxy.** The installer finds taken ports and chooses free ones for the UI and for Aethera's proxy. The proxy's ports can be changed later (Servers > Settings, `PUT /api/v1/servers/{id}/proxy/ports`); a port that something else holds is refused, with the name of the container, and nothing changes (ADR 0017).
- **Change the port of the UI** in Settings > System, or with `aethera port <n>` on the host. The port is checked first, and the old one comes back when the control plane does not start on the new one.
- **The Coolify import covers databases, one-click services, volumes and scheduled tasks.** Databases keep their image, user and password, services become compose applications, and everything answers to the host name it had in Coolify, so connection strings stay as they are. Nothing is deployed, volumes are empty until their data is moved, and scheduled tasks are switched off (ADR 0018).
- **Move applications one by one, without an interruption** (application > Overview > *Move from Coolify*). Coolify's proxy passes the visitors on, the old copy is stopped last and kept, and *Back to Coolify* undoes it. An application that does not work here is refused or goes back by itself. It reaches the databases that are still in Coolify under the names in its variables (`/api/v1/applications/{id}/handover`, ADR 0019).
- **Move databases and volumes with their data.** Coolify's copy is stopped, its volumes are archived and unpacked here, and the database starts under the same host name and on the same port. Applications that use it cannot reach it meanwhile; visitors of an application with files wait instead of getting an error. Coolify's volumes are only read, and a move that does not work starts its copy again (`/api/v1/services/{id}/handover`, ADR 0020).
- **Take ports 80 and 443 over without refusing a visitor** (Servers > Settings), with Coolify's certificates, so browsers see no change. The panel lists every site Coolify's proxy serves and whether Aethera can serve it, and *Prepare the sites* adds missing addresses. A site that does not work through the new proxy stops the takeover before anybody is sent there. *Give the ports back to Coolify* undoes it (`/api/v1/servers/{id}/proxy/takeover`, ADR 0021).
- **Remove Coolify when everything has moved** (Servers > Settings), in three steps that are confirmed one by one: its containers, its volumes, the archives of them. What is still only in Coolify has to be ticked by itself, a volume that was never copied is archived before it is deleted, and whatever is not Coolify's is left alone (`/api/v1/servers/{id}/coolify`, ADR 0022).
- **Publish the host ports the file asks for** (compose applications > Build): off lets a compose file from a repository run while something else holds its ports. Off for applications imported from Coolify.

Moving, taking over and removing need an administrator.

### Changed
- The Coolify import no longer publishes the host ports of applications unless asked to (`includePublishedPorts`), and a port in a Coolify domain (`https://app.example.com:3000`) is used as the container port.
- The proxy's image is pulled before the running proxy is replaced, so a registry that is down no longer takes the sites offline.
- **The weekly cleanup leaves other platforms alone.** On a server that also runs containers of something else, only Aethera's own unused images and networks are removed, and the build cache stays. Before, it removed every unused image older than a week, for example those Coolify keeps for its rollback, the first time two minutes after the installation.

### Fixed
- **Environments and workloads created within the same minute could share a network or a container name.** An import could connect production with development that way, or let one application replace another of the same name. New ones are safe. Existing ones keep their names: if two environments of an installation share a network (`docker network ls` shows fewer `aethera-env-` networks than there are environments in use), create one of them anew.
- Two first saves of the same setting at once (two backup verifications, for example) failed with a database error.
- Running the installer again without `--http-port` or `--grpc-port` put those ports back to 8080 and 9443.

## [0.4.0] - 2026-12-26

Update with *Update to 0.4.0* in Settings or `aethera update`. Database migrations `AddGitCredentialHost`, `AddPreviewIsolationAndWebhookReplay`, `AddDeployHooksAndWatchPaths`, `AddSharedVariables`, `AddChatNotificationChannels` and `AddGitHubApps`. Update the control plane and the agents together.

### Added
- **Import from Coolify** (Settings > Import, administrators): a preview that changes nothing, then creation of the chosen applications with their projects, environments, settings and variables. Nothing is deployed and automatic deploys stay off. Services, databases and volumes are not imported ([migration guide](docs/migration-from-coolify.md)).
- **Commands before and after a deployment** (application > Build): the first runs in the version that is running now, the second in the new one once it is healthy, for example migrations. A failure fails the deployment and the previous version keeps serving (compose applications have no automatic way back). Previews do not run them. They need the agent, not an SSH server.
- **Web terminal**: administrators open a shell in a running container from the browser. Audited (not recorded), limited in number and time, and a server can refuse it in `agent.yaml` (`disable_terminal`). Needs an updated agent (ADR 0016).
- **GitHub App** (Settings > Git credentials > Connect GitHub): created on GitHub from Aethera, clones private repositories with one-repository tokens, and deploys on push and previews pull requests without a webhook per repository (ADR 0015).
- **Discord, Slack and Telegram notification channels** (Settings > Notifications). The webhook URL or bot token is stored as a secret and never returned; event text cannot mention people or channels.
- **Shared variables** of a project or an environment (project page). An application's variable refers to them with `{{project.NAME}}` or `{{environment.NAME}}`, alone or inside a longer value; a value that contains a secret stays a secret, and previews without production sharing do not get it.
- **Watch paths:** a git push deploys only when a changed file matches. When the payload does not list every changed file (force push, new branch, very large push), it deploys.

### Security
- **A git credential is only used for its own server.** Credentials have a `host` (`github.com` and `gitlab.com` by default, required for a generic provider). The migration fills it from the applications that use each credential; where they disagree, or a generic credential is unused, an administrator sets it under Settings > Git before the credential works again. The agent sends a token only to the repository's own host and limits git to the `http`, `https`, `ssh` and `git` transports.
- **A registry's password is only used for images of that registry.** Write the image with the registry's host (`ghcr.io/you/app`); an application whose image is on another host than its registry no longer deploys (`registry.host_mismatch`).
- **Routing labels are Aethera's.** Compose files may not set `traefik.*` or `aethera.*` labels (`compose.label_managed`), and images that carry `traefik.*` labels are not started. Give the service a domain instead, or use an application's custom labels (administrators).
- **Compose projects cannot take over what is not theirs.** An existing volume or network of another project is refused; a repository's compose file may not publish privileged ports or Aethera's own, or declare networks named `aethera-*`.
- **The UI behind its domain sees the real client and https without configuration.** Aethera's proxy adds a secret header to the control plane's route, so live updates, the `__Host-` cookie, the login rate limit and audit addresses work with `AETHERA_TRUSTED_PROXIES` empty.
- **Previews are isolated from production.** A preview gets the plain and preview-only variables, not the application's secrets, and does not join its networks. An administrator can turn on *Give previews the application's secrets and networks* (never applies to forks). This is off for existing applications too: previews that need a database need a preview variable pointing at one, or that setting.
- **Smaller fixes:** the agent remembers SSH host keys of repositories without pinned ones; over HTTPS only the `__Host-` cookie is accepted; `aethera reset-password` also revokes the user's API tokens (changing the password in Settings can, on request); git webhooks are rate limited and a repeated payload is ignored for 24 hours; webhook secrets have their own purpose.
- **A new installation is closed by default.** First-run setup asks for the installer's setup token, and with `--domain`, `--admin-email` and the local agent the plain HTTP port listens on 127.0.0.1 only (`--expose-http` keeps it open). Existing installations keep their settings; `aethera doctor` points out what is still open.

### Changed
- `POST /api/v1/git-credentials` requires `host` for a generic provider; new `PATCH /api/v1/git-credentials/{id}`.
- **Import .env** stores the names you tick as secrets (`secretKeys` in the API) and replaces existing plain values when asked (ticked by default in the UI). A plain variable can be turned into a secret from its edit dialog.

### Fixed
- *Import .env* skipped every variable that already existed although the dialog said it updates them.
- Adding a secret variable again after deleting it no longer fails because the old secret still has the name.
- *Import .env* no longer fails for a secret whose variable name is very long.

## [0.3.0] - 2026-12-22

Update with *Update to 0.3.0* in Settings or `aethera update`. No database migration. Additive agent protocol v1 fields (`Welcome.control_plane_endpoints`, `ComposeUp.selective`): older agents keep working, and updating agents enables multi-endpoint failover, mesh persistence, disk guardrail, and selective Compose deploys.

### Added
- **Multi-endpoint control-plane failover for agents** (`Welcome.control_plane_endpoints`, `Aethera:Agents:AdditionalEndpoints`, `enrollment.json` `endpoints[]`). Remote agents persist the list and fail over across endpoints without re-enrollment; the colocated `local` agent stays on loopback.
- **Local WireGuard mesh persistence** on agents (`<state>/state/mesh.json`, `0600`, public keys and peer metadata only — private key stays in `mesh.key`). Re-applied on agent startup before waiting for the control plane, and removed when the mesh is removed.
- **Autonomous agent disk guardrail** (`policy.disk_guardrail_percent`, default `92`, `0` disables; `policy.disk_guardrail_cooldown_minutes`, default `30`). Works while offline and prunes only dangling images and BuildKit build cache (never volumes, stopped containers, or tagged images).
- **Dead-man's switch** external heartbeat ping (`GET/PUT /api/v1/system/dead-man-switch`, `POST /api/v1/system/dead-man-switch/test`) with encrypted URL storage, SSRF validation, and DB connectivity check before each ping.
- **Encrypted Recovery Kit (`ARK1`)** (`POST /api/v1/system/recovery-kit`), master key backup confirmation (`POST /api/v1/system/master-key/confirm`), `aethera recover --kit <file> (--backup <file> | --from-s3)`, and host CLI verbs `recovery-kit-decrypt`, `backup-download`, and `backup-verify`.
- **Restore verification drill** (`backup.verify`, `POST /api/v1/system/backup-policy/verify`, monthly automatic check) validating stored SHA-256, AEB1 decryption, and `pg_restore --list` without touching the live database.
- **Resilience overview and diagnostics** (`GET /api/v1/system/resilience`, `GET /api/v1/system/doctor`, and `aethera doctor`).
- **Off-site control-plane backup option on destination creation** (`backupControlPlane` on `POST /api/v1/backup-destinations`, checked by default in the UI when no control-plane backup policy exists yet).
- **Selective Docker Compose redeploys** (`ComposeUp.selective`), keeping unchanged running services untouched when top-level config and upstream dependencies have not changed.
- **Release channels (`stable` / `prerelease`)** persisted in `instance_settings` (`GET/PUT /api/v1/system/update-channel`) and update pre-flight checks in `GET /api/v1/system/version`.
- **Proactive agent certificate expiry alerts** (`AgentCertificateDetector`, warning within 7 days, critical within 2 days or expired, resolved on renewal).
- **Dedicated-master warning** in Resilience overview and Servers view when two or more active servers exist and the `local` (`master`) server still carries `worker` or `build` roles (or no roles).
- **Status bar resource meters:** compact live CPU, RAM, and disk usage micro-bars in the bottom status bar aggregated from `GET /api/v1/servers/capacity`, linking to `/servers`.

## [0.2.6] - 2026-12-22

Update with *Update to 0.2.6* in Settings or `aethera update`. No database migration and no agent protocol change.

### Added
- **Application header links:** domains and public HTTP published ports appear directly beneath the application name with a copy button and a `Links` dropdown when there are multiple links. Wildcard domains are shown without creating a broken link, and managing domains stays in the Domains tab.
- **MongoDB 4.4 option** in the service template for servers whose CPU lacks AVX support (`8.0` stays the default). Note that MongoDB 4.4 is end of life upstream and no longer receives security patches.

### Fixed
- **Status bar version** now reads the running version from `GET /api/v1/system/version` instead of `src/web/package.json` (`0.1.0`), and shows the `beta` badge only for `0.x` releases.
- **Double scrollbar** in the app shell caused by `position: absolute` / `sr-only` elements escaping `<main>` (missing `relative`) and missing `min-h-0` on inner flex columns.
- **Health check failure diagnostics:** when a container crashes or crash-loops, the failure message now reports the actual cause (missing AVX with a MongoDB-specific hint for `mongo` images, OOM kills, `SIGILL`/exit code `132`, or stopped/restarting container states) instead of only `probe host "..." cannot be resolved`.
- **Copy from the `Links` dropdown** now works over plain HTTP panels (`[role="menu"]` added to the fallback textarea container lookup).

### Changed
- Routine dependency updates across NuGet (including `YamlDotNet` 18.1.2, `AWSSDK.S3`, `Scalar.AspNetCore`, `MailKit`, `Google.Protobuf`), npm, and Go (`google.golang.org/grpc`).

## [0.2.5] - 2026-12-18

Update with *Update to 0.2.5* in Settings or `aethera update`. No database migration and no agent protocol change.

### Added
- **A "Redeploy to apply" prompt after saving settings that only take effect on the next deployment.** Ports, environment variables, volumes, domains, a service's version, resource limits, priority, strategy and restart policy, the health check, the tag and pull policy of an application's Docker image and custom labels are written to the configuration at once but reach the container only when it is created again. Saving them gave no hint of that, so a published port (5432 on a Postgres service, say) stayed closed until someone redeployed on their own. The application and service pages now ask *Later* or *Redeploy now* after a successful save; *Redeploy now* starts the deployment and opens it. For a service the dialog also says that open connections are dropped and that the data in its volumes is kept. Nothing is asked for an application or service that has never been deployed, after a failed save, or when the save changed nothing. The Git, Dockerfile and compose source settings, the build server and *Make primary* do not ask yet.

### Fixed
- The **Copy** button in dialogs such as *Reveal* on an environment variable (a service's `POSTGRES_PASSWORD`, for instance) copied nothing when the panel is served over plain http, yet still said "Copied". It copies now, and says "Copied" only when the whole text was selected for the copy. (#51)

### Security
- The ASP.NET Core and Entity Framework Core packages move from 10.0.15 to 10.0.16. Two ASP.NET Core denial-of-service advisories (GHSA-47j5-f64q-w7xc, GHSA-fq9x-gv3c-8fxr) were published against 10.0.15, which 0.2.4 shipped with, and are fixed in 10.0.16.

### Changed
- Dependency updates: the API reference UI (Scalar.AspNetCore) from 2.21.0 to 3.4.3, the Docker CLI in the updater image from 28 to 29, `gopsutil` in the agent to 4.26.11, and routine NuGet and npm updates (StackExchange.Redis 3.5.0, the Npgsql EF Core provider 10.0.4, the AWS SDK for S3 4.1.4, lucide-react 1.86 and others).

## [0.2.4] - 2026-11-27

Update with *Update to 0.2.4* in Settings or `aethera update`. The database migration runs when the control plane starts. Nothing changes at sign-in until someone turns two-factor authentication on.

### Added
- **Two-factor authentication** for UI sign-ins with any authenticator app (TOTP). Set it up in Settings > Account: scan the QR code, confirm a code, save the ten one-time recovery codes. Sign-in then asks for a code after the password; a recovery code works when the phone is not at hand. Wrong codes count towards the account lockout, a code is accepted only once, and attempts are rate limited. The secret is encrypted with the master key. Guide: [`docs/two-factor.md`](docs/two-factor.md).
- Owners can **require two-factor authentication** for the organization (Settings > Members). Members without it can only set it up until they have; the members list shows who has it. API tokens are not affected.
- `sudo aethera reset-2fa <email>` turns two-factor authentication off for someone who lost both the phone and the recovery codes (clears the lockout, signs them out; the password stays).
- **Deploy a specific image tag**: `POST /api/v1/applications/{id}/deployments` takes `imageTag` (a tag, a `sha256:` digest or a full reference of the application's own image) for applications whose source is a Docker image. The deployment records it, so a rollback runs that exact image again; the configured tag is unchanged. A tag on a git or compose application or a service answers 422 `image_tag.not_image_source`. `reason` is now recorded in the audit log. Guide with a GitHub Actions example: [`docs/ci-deploys.md`](docs/ci-deploys.md).
- Audit events for two-factor enrolment, turning it on and off, recovery code use, new recovery codes and host resets.

### Changed
- `POST /auth/login` answers `401 auth.two_factor_required` with a `challenge` (and no session) when the account has two-factor authentication; finish with `POST /auth/login/two-factor`. `GET /auth/me` adds `twoFactorEnabled` and `twoFactorEnrolmentRequired`; users and deployments add `twoFactorEnabled` and `imageTag`. Database migration `AddTwoFactorAndImageTag` runs on start.

## [0.2.3] - 2026-11-21

Update with *Update to 0.2.3* in Settings or `aethera update`.

### Fixed
- The **MinIO** service template deploys again. MinIO no longer publishes its community images (`minio/minio` is gone from Docker Hub, and from quay.io), so the image pull failed with "pull access denied". The template now uses `pgsty/silo` (PGSTY Silo, the maintained community build of the MinIO server, with the web console) pinned to `RELEASE.2026-11-12T00-00-00Z`; the start command, `MINIO_*` variables, ports, `/data` volume and health check are unchanged. **Existing MinIO services** keep the image they were created with: change it to `pgsty/silo:RELEASE.2026-11-12T00-00-00Z` in the service's settings and redeploy (the data in `/data` is read as is).
- Deleting a server no longer fails with 409 when its agent is connected: a heartbeat landing during the delete made it look like a conflicting edit. The delete also takes its locks in the same order as certificate renewal and credential updates, so it cannot deadlock with them; a server that stays busy answers 409 `server.busy`.

## [0.2.2] - 2026-11-07

### Added
- Application logo and description

## [0.2.1] - 2026-10-31

From 0.2.0, update with *Update to 0.2.1* in Settings or `aethera update`. From 0.1, follow "Upgrading from 0.1" under 0.2.0 with `--version 0.2.1`.

### Fixed
- A deployment's log shows what the server printed: the output of `docker compose build` and `up` appears live in the Deploy log, and an image build's output in the Build log. The control plane dropped compose output (the agent sends it under a stream id it did not recognise) and filed build output where nothing read it, so a failed deployment said only "compose up: exit status 1". The same fix brings back the output of scheduled task runs.
- A compose project that does not start names the service that stopped and why: the deployment log lists every service's state (exited with code 1, unhealthy, not started) with the last lines of the output of each one that stopped, and the failure message names them.

## [0.2.0] - 2026-10-31

Still **beta**. 0.2 makes Aethera a multi-server platform: builds on one server and the result on another, a private network between servers, and a preview for every pull request.

### Upgrading from 0.1
Update **once** with the installer, not with *Update to X* or `aethera update`: 0.2 changes the stack itself (the agent needs `NET_ADMIN` for the private network, the control plane joins the proxy network under an alias), and the updater of 0.1 keeps the old compose file. The installer keeps `.env` and all data:
```bash
curl -fsSL https://github.com/MihaiM21/aethera-forge/releases/download/v0.2.0/install.sh | sudo bash -s -- --version 0.2.0
```
From 0.2.0 on, updates bring the new release's compose file along.

### Multi-server
- **Server roles** (Master, Build, Storage, Worker) guide placement: applications go to workers, databases and stateful services to storage servers, builds to build servers. A server with no roles accepts everything, so one-server installs do not change.
- **Automatic server choice**: an application or service created without a server is placed on an eligible server with enough unreserved memory (the most free memory wins); `/placement/suggest` says why. Choosing by hand still wins.
- **Build on one server, run on another**: an application can name a build server; the image travels through a registry configured in Aethera (GHCR, Docker Hub or a private one, with a namespace). Rollbacks pull the same reference, so they work on any server.
- **Build quota**: builds run in a BuildKit builder container per server with the server's build CPU and memory limits, on top of the concurrent-build limit.
- **Resources tab** with CPU and memory limits and reservations, and a **priority** (low / normal / high, mapped to CPU shares and the OOM score). A **capacity view** across servers shows cores, memory, disk, live usage and what is reserved, with an over-commit warning.
- **Moving** an application or service to another server redeploys it there (volumes stay behind, with a warning).

### Private network
- **WireGuard mesh managed by the agent** (`aethera0`, one address per server from `10.210.0.0/16`, UDP 51820, full mesh). Private keys are generated on each server and never leave it. Off by default; Settings > Network turns it on.
- **Tailscale option**: a server already on a tailnet uses its `tailscale0` address.
- **Private ports**: a published port binds to the public interface, the server's mesh address or loopback. A database bound to the mesh is reachable from apps on other servers and never from the internet; connection strings in the UI use the mesh address.

### Pull request previews
- **GitHub and GitLab**: an opened or updated pull/merge request deploys a preview at `pr-<number>-<app host>`; closing or merging it tears the preview down, and a sweep removes stale ones.
- The preview URL is posted and kept up to date as a **comment on the pull request** when the git credential is a token.
- **Pull requests from forks are ignored** unless the application allows them (they would run untrusted code with the app's secrets). **Preview-only variables** override the regular ones; each preview has its own containers and volumes, and the number of active previews per application is capped.

### Domains and deployments
- **Automatic domains** like Coolify: new applications (and services with an HTTP port) get `<slug>-<random>.<base>`, where the base is the server's wildcard domain or `<ip>.sslip.io`, so an app is reachable without any DNS setup.
- The **dashboard domain** and the Let's Encrypt email are set in Settings; the proxy routes are updated live.
- **First-try deployments**: the port comes from the image's `EXPOSE`, liveness checks fit the workload, containers are recreated safely, and a failed deployment shows the container's logs.

### Fixed
- Updates (`aethera update` and *Update to X*) install the new release's compose file instead of keeping the old one, so a release that changes the stack itself takes effect without re-running `install.sh`. The old file is kept and comes back on a rollback; an installation that cannot download it keeps its current file. `AETHERA_RELEASE_URL` points it at a mirror.
- Deleting a registry in the UI sends the confirmation the API requires.
- A restore into a new service finishes only once that service is running.
- A pull request closed while its preview was deploying no longer fails with a conflict.
- A job whose lease ran out can no longer be claimed again before its note is written.

## [0.1.0] - unreleased

First release, **beta**: the API and the configuration may still change between 0.x releases, and you should back up before every update. Everything below is new. Release candidates are published as `v0.1.0-rc.N` pre-releases and installed with `install.sh --version 0.1.0-rc.N`.

### Release 0.1 (what the Turn One cut-over from Coolify needs)
- **Backups** to any S3-compatible destination (Cloudflare R2 recommended) or a local folder: PostgreSQL (`pg_dump -Fc`), MongoDB (`mongodump --archive --gzip`), Redis (RDB, off by default), volume archives and Aethera's own database. The agent streams to S3 with client-side encryption (key derived from the master key); a cron schedule per service (default 03:00), "back up now", retention 7 daily / 4 weekly / 6 monthly, restore into the same service (confirmed) or into a new one.
- **Email notifications** like Coolify (SMTP or Resend, a test email, per-event settings for deployments, backups, scheduled tasks, server unreachable, disk and memory, containers, certificates and updates; success events off by default; recipients are members or a list) and a signed **webhook** channel. Alerts are stored with deduplication, recovery messages and a reminder every six hours while open; the Monitoring section shows them.
- **Scheduled tasks** (Coolify-style cron): a command run inside the workload's container through a typed, allowlisted agent command (never a host shell), "run now", history with logs, email on failure.
- **Docker Compose from the repository**: the compose file is read from the Git repository (path configurable), `build:` services are supported, and each compose service can have its own domains. Inline compose still works.
- **Domains and proxy**: Cloudflare DNS-01 with an API token (wildcards, certificates before the DNS switch), a DNS check that understands the Cloudflare proxy, www to apex redirects, path-prefix stripping, basic auth and custom Traefik labels (administrators).
- **Hardening**: a full bug hunt before the release. Sign-in works over plain `http://<ip>:8080` (the session cookie now follows the request scheme; the login page warns about plain HTTP); this machine's agent runs in the host network namespace on Linux, so template databases pass their health checks and the agent survives a restart of the control plane (`docker-compose.desktop.yml` keeps the old mode on Docker Desktop); `install.sh --version` accepts `v0.1.0-rc.1` and `0.1.0-rc.1`; the Redis template applies its generated password and keeps an append-only file; `sudo aethera reset-password <email>`; registry **Test connection** (Docker Registry v2, Bearer and Basic); multi-arch images are cross-compiled instead of built under QEMU.
- **Beta labelling**: a `beta` badge next to the version in the UI, README and install guide say what beta means.
- Docs: install guide (HTTPS needs `--acme-email`, bind mounts only under `/var/lib/aethera`, public GHCR packages, agent networking on Docker Desktop and Linux), and the Coolify migration guide with MongoDB, backups, Cloudflare and compose from the repository.

### Install and operate
- One-line installer (`install.sh`): Docker if missing, generated database password and master key, control plane + PostgreSQL + Redis, optional first owner and an agent for the same machine, connected automatically. `/install-agent.sh` adds more servers (systemd service, checksum-verified download).
- `install.sh --from-source [ref]` (also the automatic fallback while no release exists) builds the stack from the repository; `install.ps1` does the same on Windows/macOS with Docker Desktop.
- Release images on GHCR for linux/amd64 and linux/arm64 (`control-plane`, `agent`, `updater`), static agent binaries and `SHA256SUMS` as release assets.
- Updates: the control plane checks the GitHub releases and shows the new version with its notes; one click (or `aethera update`) backs up the database, pulls the images, restarts and **rolls back with the database restored** if the new version does not start. Agents update themselves on request.
- **One server is enough**: the stack contains an agent container for the machine it runs on. Once the first owner has registered, the control plane connects it as the `local` server by itself (a one-time join token handed over through a shared volume), so applications can be deployed right away. **Use this machine** on the Servers page does the same on demand; `AETHERA_AUTO_LOCAL_SERVER=false` / `--no-agent` opt out.
- Database safety: a backup before every migration of an existing installation, a refusal to start on a database newer than the code, daily `pg_dump` backups (newest seven kept).
- Housekeeping: log, event, session and audit-log retention, and a weekly prune of images, networks and build cache on every connected server (never volumes, rollback images kept). Settings > System shows the values, the backups and the last run, and can run it now.
- The `aethera` command: `status`, `logs`, `update`, `backup`, `restore`, `reset-password`.

### Product
- Projects (with templates), applications from Git (public, token, deploy key), images and compose files; Dockerfile, Nixpacks, static and image builds with detection; environment variables with secrets; domains with DNS checks and Let's Encrypt through Aethera's own Traefik per server; volumes, networks, resource limits and health checks.
- Deployments: nine-step pipeline, live build and deploy logs (search, filter, download), low-downtime and recreate strategies, automatic deploys from GitHub, GitLab and generic webhooks, rollback to any kept image, failure shown at the step that failed.
- Services from YAML templates (PostgreSQL, MySQL, MariaDB, Redis, MongoDB, InfluxDB, Grafana, Prometheus, MinIO) with generated credentials stored as secrets, reachable from the applications of the same environment by name.
- Dashboard, servers (live status on separate axes, metrics, Docker inventory, prune), domains, secrets (reveal for administrators, audited), registries, members and roles, API tokens with scopes, git credentials and the audit log.
- Web UI: dark by default with a light theme, keyboard operable, usable on a phone.

### Platform
- .NET control plane (REST API with OpenAPI, durable job queue on PostgreSQL, live logs over SignalR), Go agent (outbound mutual-TLS gRPC stream, typed allowlisted commands only, SSH fallback transport for servers without an agent), static Next.js UI served by the API.
- Trust model: roles (viewer, developer, admin, owner), token scopes, secrets encrypted with a master key, root-equivalent container settings restricted to administrators ([ADR 0006](docs/architecture/0006-trust-model.md)).

### Known limits
- No Discord, Slack or Telegram notifications, no CLI beyond `aethera` on the host, no automatic DNS record creation (R3).
- Docker Desktop (the Windows and macOS installer) is for trying Aethera out: the agent there cannot reach containers on environment networks.
- The Nixpacks engine has not been run against the real CLI.
- Agent binaries are not signed; the checksum next to the release is the integrity check.
- One API instance. Backups stay on the machine they were taken on.

Details: [ADR 0007](docs/architecture/0007-build-and-deploy.md), [ADR 0008](docs/architecture/0008-product-ui.md), [ADR 0009](docs/architecture/0009-packaging-and-self-ops.md).
