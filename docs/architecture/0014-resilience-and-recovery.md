# ADR 0014: Control-plane resilience, disaster recovery and agent autonomy

- Status: accepted
- Date: 2026-12-22
- Scope: multi-endpoint agent failover, local WireGuard mesh persistence, autonomous disk guardrail, dead-man's switch, encrypted recovery kit, backup verification drill, host diagnostics (`aethera doctor`) and recovery (`aethera recover`), selective Compose deploys, release channels, agent certificate expiry alerts, and dedicated-master guidance
- Related: [ADR 0002](./0002-agent-communication.md) (agent protocol and PKI), [ADR 0009](./0009-packaging-and-self-ops.md) (packaging, updater, maintenance), [ADR 0010](./0010-backups-notifications-tasks.md) (AEB1 backups and notifications), [ADR 0012](./0012-multi-server-mesh-previews.md) (multi-server roles and WireGuard mesh)

## Context

Workloads and reverse proxies already keep running on agent servers when the control plane is unreachable. Several operational gaps remained:

1. Agents stored a single control-plane `endpoint` in `enrollment.json`, requiring manual updates on every server when migrating or placing a standby endpoint behind a second address.
2. WireGuard (`aethera0`) existed only in kernel memory; an agent host reboot during a control-plane outage dropped mesh connectivity until `MeshApply` arrived again.
3. Disk exhaustion on an agent host (typically from BuildKit cache or dangling images) emitted `DISK_PRESSURE` without taking safe local action while offline.
4. Alert detectors ran only inside the control plane, so a control-plane outage produced no outbound alert.
5. Off-site control-plane backups were opt-in after destination creation, had no automated decrypt/archive verification drill, and operators had no single encrypted bundle for migrating the master keyring and bootstrap parameters.
6. Compose redeploys always rebuilt and ran `up -d` across the entire project even when only a single service changed.
7. Update channels (`stable` vs pre-releases) were configurable only via environment variables, and there was no host diagnostic command or one-command recovery flow.
8. Agent client certificates expire after 30 days (renewed when 10 days remain), with no proactive alert when an offline agent nears expiry.

## Decisions

### 1. Contracts (additive v1)

- `Welcome.control_plane_endpoints` (field `12`, `repeated string`): ordered list of `host:port` endpoints the agent may dial (primary first, additional failover endpoints after).
- `ComposeUp.selective` (field `9`, `bool`): when `true` and `services` is empty and `force_recreate` is `false`, the agent skips unchanged, currently running services.
- No database migration is required. Instance-level resilience settings reuse `instance_settings` under reserved keys:
  - `resilience.dead_man_switch` (URL encrypted with `ISecretProtector`, interval, enabled flag, last ping status)
  - `resilience.master_key_confirmation` (timestamp, keyring version, confirming user id)
  - `resilience.last_verify` (timestamp, status, run id, object key, entry count, error)
  - `resilience.update_channel` (`stable` or `prerelease`)

### 2. Multi-endpoint failover

- Control plane: `Aethera:Agents:AdditionalEndpoints` (string array, env `Aethera__Agents__AdditionalEndpoints__0`, ...) appended after `EffectivePublicEndpoint`, deduplicated and validated non-empty.
- Agent: `Identity.Endpoints` persists the list in `enrollment.json` alongside `Endpoint` (kept in sync with the primary for backward compatibility) and `KeepEndpoint` (set by `enroll --keep-endpoint`).
- When `KeepEndpoint` is `true` (the colocated `local` agent container dialing `127.0.0.1`), remote endpoint lists in `Welcome` are ignored.
- On connection failure, `transport.Client` cycles through the endpoint list and retains the endpoint that last reached `Welcome`. `enroll.Renew` tries the active endpoints in order.

### 3. Local WireGuard mesh persistence

- On a successful `MeshApply` for WireGuard, the agent writes the validated config snapshot atomically to `<state>/state/mesh.json` (`0600`). It holds only public keys, endpoints, interface address, CIDR, MTU, and listen port; the private key stays solely in `mesh.key`.
- On `MeshRemove`, `mesh.json` is deleted so a deliberately disabled mesh is never re-enabled on restart.
- During `agent.Run`, before waiting on the control-plane stream, the agent calls `mesh.Restore()` to re-apply `aethera0` from `mesh.json`. Failures are logged and never block agent startup.

### 4. Autonomous disk guardrail

- `agent.yaml` gains `policy.disk_guardrail_percent` (default `92`, valid `0` to disable or `50..99`) and `policy.disk_guardrail_cooldown_minutes` (default `30`).
- An offline-capable disk check runs periodically on the agent (independent of the gRPC session) against `/`, `/var/lib/docker`, and `state_dir`.
- When usage meets or exceeds the threshold and the cooldown has elapsed, the agent removes only dangling images and BuildKit build cache. Named volumes, stopped containers, and tagged/in-use images are never touched. A `DISK_PRESSURE` event is emitted/buffered for the control plane.

### 5. Dead-man's switch

- Admin endpoint `GET/PUT /api/v1/system/dead-man-switch` and `POST /api/v1/system/dead-man-switch/test` (scope `admin`).
- The target URL often carries a secret token, so it is encrypted at rest with `ISecretProtector` (associated data `instance_setting:resilience.dead_man_switch`), never echoed back in full (`hasUrl`, masked host/summary only), and never logged.
- Outbound URL validation reuses `WebhookTargetPolicy` (HTTPS only, SSRF blocks for loopback/private/link-local/metadata unless private webhook targets are explicitly enabled), with redirects disabled.
- `DeadManSwitchService` pings the URL via HTTP `GET` on the configured interval (30–3600 s, default 60 s) only after confirming PostgreSQL connectivity (`SELECT 1`). If the control plane or database stalls or crashes, external monitoring stops receiving heartbeats and alerts.

### 6. Encrypted Recovery Kit (`ARK1`) and off-site control-plane backup

- Format `ARK1`:
  ```text
  "ARK1" | version (0x01) | pbkdf2_iterations (uint32 BE) | salt (32 bytes) | AEB1 stream
  ```
  The AEB1 stream key is derived with `PBKDF2-HMAC-SHA256(passphrase, salt, iterations, 32)` (default 600,000 iterations). It reuses `Aeb1Encryptor` / `Aeb1Decryptor` so truncation or tampering fails authentication.
- Manifest JSON (`format: "aethera-recovery-kit/v1"`): creation time, app version, `publicEndpoint`, `additionalEndpoints`, `caFingerprintSha256`, `masterKeyVersion`, `masterKeys` (all configured versions in `MasterKeyring`, base64), and optional S3 backup destination metadata (`endpoint`, `region`, `bucket`, `pathPrefix`, `forcePathStyle`, plus `accessKeyId`/`secretAccessKey` only when the administrator explicitly checks `includeS3Credentials`).
- `POST /api/v1/system/recovery-kit` (Admin, scope `admin`, passphrase >= 12 chars) returns the kit as `application/octet-stream` and writes audit event `system.recovery_kit_exported` with no key or passphrase material.
- When creating an S3 backup destination, the API accepts optional `backupControlPlane` (`bool`, creating an enabled daily `03:00 UTC` control-plane policy if none exists yet). The UI checks this option by default when no control-plane policy exists.
- Master key confirmation: `POST /api/v1/system/master-key/confirm` records that an administrator verified an off-host copy of the current keyring version.

### 7. Restore verification drill

- `POST /api/v1/system/backup-policy/verify` (Admin, scope `admin`) enqueues a `backup.verify` job (and a periodic monthly sweep runs when a succeeded S3 control-plane backup exists).
- The job downloads the newest succeeded control-plane `.pgdump.aeb` object through `IBackupObjectStore`, verifies its stored SHA-256, decrypts the full AEB1 stream through `MasterKeyring`, and runs `pg_restore --list` on the decrypted dump without touching the live database. If `pg_restore` is absent, decryption and SHA-256 are still verified and the archive listing step is noted as skipped.
- Outcome is persisted in `resilience.last_verify`, surfaced in `GET /api/v1/system/resilience`, and published to `INotifier` on failure or recovery (`AlertKey = "backup-verify:controlplane"`).

### 8. Host CLI verbs (`aethera doctor`, `aethera recover`)

- Control-plane binary verbs (run via `docker compose run --rm -T --no-deps --entrypoint dotnet aethera Aethera.Api.dll ...` during recovery, or `docker compose exec -T aethera` for `backup-verify` on a running stack):
  - `recovery-kit-decrypt <in|-> <out|->`: reads passphrase from `AETHERA_RECOVERY_PASSPHRASE` or stdin (never argv) and decrypts `ARK1` JSON.
  - `backup-download <objectKey|latest> <out|->`: downloads a control-plane backup from an S3-compatible store using env credentials (`AETHERA_S3_*`) so the host needs no `aws` CLI.
  - `backup-verify <in|->`: verifies AEB1 authentication against the configured `MasterKeyring` and reports byte count.
- `deploy/aethera-ctl.sh`:
  - `aethera doctor`: checks Docker, container states, `/ready`, `.env` permissions and `AETHERA_MASTER_KEY`, disk usage, local backups, `pg_dump`/`pg_restore`, and gRPC listener status. Also exposed in-app via `GET /api/v1/system/doctor`.
  - `aethera recover --kit <file> [--backup <file> | --from-s3]`: decrypts the kit, validates master key material, updates `.env` keys safely, downloads the newest control-plane backup when `--from-s3` is requested, decrypts AEB1, restores PostgreSQL while the control plane is stopped, restarts the stack, and verifies `/ready`.

### 9. Selective Compose deploy

- When `ComposeUp.selective` is `true`, the agent computes a per-service SHA-256 fingerprint from the resolved `docker compose config --format json` definition, per-service `build.context` file contents (bounded; falling back to the Git commit SHA when the context is unreadable or exceeds the walk cap), and any top-level config (`volumes`, `networks`, `configs`, `secrets`, `x-*`).
- Fingerprints are persisted atomically to `<projectDir>/state.aethera-hashes.json` (`0600`) after a successful `up`.
- If top-level config is unchanged, no previous hash is missing, changed services are a strict non-empty subset, and every unchanged service is currently running, the agent builds only changed buildable services and runs `docker compose up -d` for `<changed...>` (adding `--no-deps` when the changed services have no internal `depends_on` edges among themselves, and `--wait` when requested). Any dependency chain whose upstream dependency changed is included transitively. Otherwise it falls back transparently to a full project `up`.

### 10. Release channels and update pre-flight checks

- `GET/PUT /api/v1/system/update-channel` persists `stable` or `prerelease` in `instance_settings` (falling back to `Aethera:Updates:IncludePrereleases` when unset). Changing the channel updates `ReleaseChecker` and clears stale release state immediately.
- `GET /api/v1/system/version` exposes `channel`, `preflight` checks (updater reachability, database backup availability, connected agent version compatibility against the target), so operators see risks before updating.

### 11. Agent certificate expiry alerts and dedicated-master action

- `AgentCertificateDetector` checks active agent servers' `CertExpiresAt`. Within 7 days it opens a warning (`agent_cert:<serverId>`), within 2 days or expired it escalates to critical, and renewal resolves the alert automatically.
- `GET /api/v1/system/resilience` flags when an organization has 2 or more active servers and the `local` (`Master`) server still carries `Worker` or `Build` roles (or no roles), linking operators to the server's settings page to keep workloads and builds off the control-plane host. Single-server installs keep `MasterFallback` eligibility unchanged (per ADR 0012).

## Security notes

- Dead-man's switch URLs and recovery kit contents are never logged, audited in plaintext, or passed on process command lines.
- `mesh.json` contains zero private key material.
- Autonomous disk guardrail never deletes volumes, stopped containers, or tagged images.
- `ARK1` uses PBKDF2-HMAC-SHA256 (600,000 iterations) + AEB1 (AES-256-GCM chunked with final-chunk flag); altering the salt or iteration count derives a different key and fails AEB1 authentication, and altering the magic or version byte is rejected during header parsing.
- Selective Compose never weakens policy checks: `docker compose config` vetting still runs over the entire project before any build or start.

## Consequences

- Agents survive master migrations and multi-endpoint failover without re-enrollment, and keep WireGuard mesh links up across agent reboots during outages.
- Operators gain verifiable off-site disaster recovery, automated backup verification, external outage alerting, and host diagnostics.
- Compose redeploys avoid unnecessary restarts of unchanged stateful services.
- True active-passive/active-active control-plane HA, autonomous zero-trust agent backup scheduling, and declarative `aethera.yaml` / container adoption remain separate future ADRs.
