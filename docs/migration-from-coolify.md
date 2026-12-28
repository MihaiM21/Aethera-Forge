# Migrating from Coolify to Aethera (the Turn One stack)

This guide moves a Coolify installation to Aethera without downtime you did not choose. It is written for the Turn One setup (frontend, backend, T1API production and development, docs, PostgreSQL, Redis, InfluxDB, Grafana, Prometheus) but nothing in it is specific to it: replace the names with yours.

The approach is **side by side**: Aethera comes up on a *new* server (or the same one, see "One server" below), every piece is recreated and verified there under a temporary hostname, data is copied once at the end, and DNS is switched last. Coolify keeps running and serving until you decide, so the way back is changing DNS back.

## Concepts

| Coolify | Aethera | Differences that matter |
|---|---|---|
| Server | Server | Aethera uses an agent (outbound connection, mutual TLS) instead of SSH from the control plane; an SSH transport exists as a fallback for servers you cannot install the agent on. |
| Project / environment | Project / environment | Same idea. Aethera projects have templates (empty, web + database, ...). |
| Application (Nixpacks, Dockerfile, static, compose, image) | Application | Sources: Git (public, token, deploy key), image, compose (the compose file is read from the repository, or pasted in). Builds: Dockerfile, Nixpacks, static site, image. |
| Database / service (one-click) | Service from a template | PostgreSQL, MySQL, MariaDB, Redis, MongoDB, InfluxDB, Grafana, Prometheus, MinIO. Templates are YAML, editable after creation. Generated credentials are stored as secrets. |
| Environment variables, build-time vars, secrets | Environment variables (plain, secret, build-time) | `.env` files can be imported in the Environment tab. Secret values are encrypted, masked and revealable only by administrators (audited). |
| Domains and Let's Encrypt (Traefik/Caddy) | Domains with DNS check and Let's Encrypt (Traefik) | Aethera runs its own Traefik on each server; applications on the same server share ports 80 and 443 through it. |
| Webhooks (auto deploy) | Webhooks, or a GitHub App | GitHub (HMAC), GitLab (token) and generic hosts, set up per application (the secret is shown once). A GitHub App (Settings > Git credentials > Connect GitHub) covers all its repositories without a webhook each. Watch paths work as in Coolify. |
| Shared variables | Shared variables | `{{project.NAME}}` and `{{environment.NAME}}`, as in Coolify. There are no team-wide ones: define those per project. |
| Pre / post deployment commands | Commands before and after a deployment | Application > Build. They need the agent. |
| Terminal | Web terminal | In containers only, for administrators; no shell on the server itself. |
| Rollback to a previous image | Rollback | Pick any earlier deployment whose image is still on the server; unused images are pruned weekly but rollback images are kept. |
| Persistent storage | Volumes | Named volumes or bind mounts (bind mounts of host paths need the administrator role). |
| Backups (S3) | Backups | Scheduled and on-demand backups of PostgreSQL, MongoDB, Redis and volumes to any S3-compatible destination (Cloudflare R2 works), with retention and restore: see [backups.md](backups.md). The copy in section 3 below is the one-time migration, not your backup. |
| Notifications | Email, Discord, Slack, Telegram, webhook | Per-event settings; the webhook is signed. |

## 0. Inventory what you have

In Coolify, write down for every resource: the repository and branch (or image and tag), build method and its commands, port, health check, **all environment variables** (including build-time ones), domains, volumes with their paths, and which database/service it talks to. For the databases: engine, version, database names, users and the size of the data. Coolify shows most of it on the resource page; for environment variables use "Developer view" and copy the `.env` text (it contains secrets: keep it out of chat and tickets).

Decide the cut-over order: databases last (they hold state), stateless applications first.

Applications, one-click services and databases can be imported (next but one section), so for them this inventory is a check list. Their data moves in its own step.

## 1. Install Aethera on the new server

```bash
curl -fsSL https://github.com/MihaiM21/aethera-forge/releases/latest/download/install.sh | sudo bash -s -- \
  --admin-email you@example.com --host aethera.example.com --acme-email you@example.com
```

Back up `/opt/aethera/.env`. See [install.md](install.md) for the details and for adding more servers (for example a separate build or database server, which is a good idea for production).

**One server.** Aethera can be installed on the machine Coolify is on today, with Coolify running. The installer sees that ports 80, 443 and 8080 are taken and chooses others: the UI usually comes up on 8090 and Aethera's proxy on 18080 (HTTP) and 18443 (HTTPS); it prints them at the end. Coolify's sites are not touched ([ADR 0017](architecture/0017-side-by-side-with-another-proxy.md)).

- Test an application on Aethera's proxy with the port in the address, for example `http://app.203.0.113.5.sslip.io:18080`. An HTTPS domain answers on `:18443`, with a certificate browsers warn about unless the domain uses a DNS provider.
- Open the new ports in the firewall, or reach them through an SSH tunnel.
- Both platforms share the machine's memory. Move one application at a time and stop its Coolify copy once the new one serves.
- At the end, Aethera takes ports 80 and 443 over (*Take over ports 80 and 443*, below). With Coolify's Traefik instead of Caddy, stop Coolify's proxy (`docker stop coolify-proxy`) and set **Servers > local > Settings > Proxy ports** to 80 and 443; sites are unreachable between these two steps, and new certificates are requested.
- Do not delete a resource in Coolify whose data you still need: Coolify can delete its volumes with it.

## Import the applications

Settings > Import (administrators) reads Coolify's API and creates what you choose in Aethera, in the same projects and environments:

| In Coolify | In Aethera |
|---|---|
| Application | Application, with build settings, port, health check, limits, deploy commands, watch paths, variables, volumes and scheduled tasks |
| PostgreSQL, MySQL, MariaDB, MongoDB, Redis | Service from the template, with the **same image**, user, password and limits |
| One-click service | Compose application, with its variables, domains and scheduled tasks |
| KeyDB, Dragonfly, ClickHouse, SQLite | Listed, not imported |

1. In Coolify, enable API access and create a token with the permissions `read` and `read:sensitive` (without the second one Coolify does not give out variable values). Delete the token afterwards.
2. In Aethera, enter Coolify's address and the token and press *Look at Coolify*. Nothing changes yet: you get everything it holds, what each one will become, and a warning for every setting that cannot be carried over. On the same server, use the server's address (`http://<server ip>:8000`), not `localhost`.
3. Take off what you do not want, choose the server, and import. **Nothing is deployed, automatic deploys are off and scheduled tasks are switched off**, so Coolify keeps serving and nothing runs twice.

**Former names keep working.** Coolify's applications reach a database by its identifier (`postgres://...@nca1exampledatabase00001:5432/app`). An imported database, service or application still answers to that name inside its environment, so connection strings do not have to change. It works inside the same environment, like every service name. On the server Coolify is on, a deployment also connects an application to a database it names in another environment.

**Volumes come over empty.** On the same server, do not deploy an imported database: move it with its data (below). Between two servers, copy the data yourself (section 3).

**Host ports are left out** unless you tick *Publish the same ports*, because Coolify holds them on the same server. Databases are always imported closed, also those Coolify opens to the internet; moving one with its data opens the same port, if you leave that ticked. For a compose application this is the switch *Publish the host ports the file asks for* in its Build tab; the file itself is not changed.

## Move the applications one by one (same server, Coolify with Caddy)

While Coolify's proxy keeps ports 80 and 443, each imported application can take its visitors over by itself, without an interruption ([ADR 0019](architecture/0019-moving-applications-one-by-one.md)). DNS and certificates do not change.

1. **Deploy it in Aethera.** Coolify's copy keeps serving. A database that is still in Coolify is reached under the name the variables already have; the deployment log says what was connected. From now on background jobs run in both copies, so do not wait long with the next step.
2. **Test it** on Aethera's proxy port (above).
3. **Switch:** Overview > *Move from Coolify* > *Switch to Aethera*. The application here is asked first, then the visitors move, then the Coolify copy is stopped. If the site does not work from here, everything goes back by itself.
4. **Switch off automatic deployments** of that application in Coolify. A push would start the old copy again: it gets no visitors, but it runs.
5. If something is wrong later, *Back to Coolify* starts the old copy and gives it its visitors back. Data that was written meanwhile stays in the database both use.

Coolify with Traefik cannot do this; there the applications move together, at the end.

## Move the databases and volumes (same server)

Applications can move before or after the database they use: both find it under the same name wherever it runs ([ADR 0020](architecture/0020-moving-data-from-coolify.md)).

1. **Choose a quiet moment.** The database is stopped while its data is copied. The page shows how large it is, and the free space on the server has to be about twice that. Applications that use it get errors meanwhile and must be able to connect again; most do.
2. **Move:** service > Overview > *Move from Coolify* > *Switch to Aethera*. Do not deploy it first, that is part of it. *Keep port ... open* publishes the port Coolify opens now, so that programs on your computer go on working. Who may use it is decided by your firewall, as before.
3. **Look at the applications that use it.** If something is wrong, *Back to Coolify* starts the old database on the data it had. What was written in Aethera since then stays in Aethera.
4. **Do not start the old one in Coolify again.** Two databases would answer to one name.
5. **Set up backups** for the database here ([backups.md](backups.md)).

An application with volumes (uploads, a compose file with its own database) moves the same way, with its own *Switch to Aethera*, after it was deployed here once. Visitors wait while the data is copied and then get their page. Behind Cloudflare they get an error after 100 seconds, so take *Copy its data* off and copy by hand if there is a lot.

What cannot be moved: folders of the server that Coolify mounts, and a Redis that keeps snapshots only (the page says what to do).

**The archives.** Every copy leaves an encrypted archive in `/var/lib/aethera/backups/coolify/<name>/`. Coolify's own volumes are not changed either. To get at the files of an archive:

```bash
sudo aethera backup-decrypt /var/lib/aethera/backups/coolify/<name>/<file>.tar.gz.aeb /root/data.tar.gz
tar tzf /root/data.tar.gz | head
```

Delete them when everything has worked for a while; they are not removed automatically.

## Take over ports 80 and 443 (same server, Coolify with Caddy)

When everything you want to keep has moved, Aethera's proxy takes Coolify's place. No visitor is refused, and the certificates come along ([ADR 0021](architecture/0021-taking-over-ports-80-and-443.md)).

1. **Enter an email for Let's Encrypt** in Settings > System, if there is none. Certificates are renewed with it.
2. Open **Servers > local > Settings > Proxy ports**. The panel lists every site Coolify's proxy serves. *Would stop* means that its application is still in Coolify: move it first, or accept that it goes.
3. ***Prepare the sites*** adds the addresses that are missing in Aethera and deploys those applications again. Visitors do not notice.
4. ***Take over ports 80 and 443.*** Every site is tried first. If one does not work, nothing changes and the job says which.
5. **Stop the proxy in Coolify** too (Server > Proxy), so that Coolify does not try to start it again. Coolify's own address stops working: use `http://<server ip>:8000`.

*Give the ports back to Coolify* on the same page undoes it, also with nobody refused. Until then a single application cannot go back to Coolify.

Behind Cloudflare nothing changes: it finds the same certificate on the same address. If you run a Cloudflare tunnel, point it at `http://localhost:80` before, not at the container `coolify-proxy`.

## Remove Coolify (same server)

Wait until everything has worked in Aethera for a few days: until then Coolify's stopped copies are the way back. Then open **Servers > local > Settings > Remove Coolify** ([ADR 0022](architecture/0022-removing-coolify.md)). Each step asks for the server's name.

1. ***Remove Coolify*** removes its containers, its networks and Aethera's bridges. The list shows what is *in Aethera* and what is not. Anything that would be lost has its own tick: look at it before you set it. Sites and databases go on running. **After this nothing can go back to Coolify.**
2. ***Delete volumes*** frees the disk. A volume that was never copied, such as Coolify's own database, is archived first, and is only deleted when you tick it.
3. ***Delete the archives*** removes the last copy of what was in Coolify. There is no hurry with it.

Two things are left that only you can do, on the server:

- **Coolify's SSH key.** Coolify put a key into `/root/.ssh/authorized_keys`. Open the file and delete its line (the comment at the end says `coolify`). Leave your own keys.
- **Coolify's folder** `/data/coolify`: configuration, its certificates, and files it mounted into applications. Look through it first, then remove it with `sudo rm -r /data/coolify`.

Old images go with *Unused images* in Servers > Settings > Maintenance.

Not imported, so set them up by hand (the steps below): host folders and files mounted from Coolify, custom database configuration files, TLS of databases, backup schedules, deploy keys and private repository access (add a Git credential or connect a GitHub App before the import and pick it there), basic auth, custom labels and docker options, command health checks, and variables Coolify only showed once. Coolify's preview variables are skipped.

Variables whose names look like passwords, tokens or keys become secrets. Check them. Replace a database host name only when that database was not imported. Domains are left out unless you tick *Add the domains too*: do that only once DNS points at Aethera or a DNS provider is set up (see Cloudflare below).

## 2. Recreate the stack in Aethera

Use temporary hostnames under a domain you control (for example `*.new.example.com`, set as the server's wildcard domain) so nothing collides with production names, or just the automatic sslip.io domains, which need no DNS at all.

1. **Project** per Coolify project (Projects > New, pick a template or start empty) with an environment `production` (and `development` for T1API dev).
2. **Services first**, so applications can reach them. Services > New from template: PostgreSQL (same major version as production), Redis, InfluxDB, Grafana, Prometheus. Applications in the same environment reach a service by its name on a shared network: `postgres:5432`, `redis:6379`. Nothing is published on the server's ports unless you add a published port to the service. Open each service to see the generated credentials (Environment tab, reveal needs an administrator) and its connection string.
3. **Applications** (imported, or Applications > New): repository or image, build method (detected for you; a Dockerfile in the repository wins), environment, server, domain, then deploy.
   - Paste the environment from your inventory with *Import .env* in the Environment tab. Check which names are ticked as **secret** (names that look like passwords, tokens or keys are preselected); those are stored encrypted and masked. Replace the old database and Redis hosts with the service names above.
   - **Domain**: like Coolify, an application without one gets an automatic domain, `<name>-<id>.<server ip>.sslip.io` (or `<name>-<id>.<wildcard>` once you set the server's *Wildcard domain*, Coolify's setting of the same name, in Servers > Settings). Use it to test before DNS moves; add your own domain next to it and remove it when you are done.
   - **Port**: leave it empty and Aethera uses the port the image `EXPOSE`s (Coolify's "Ports Exposes"); set it when the application listens elsewhere.
   - **Health check**: set the path the application answers on (or TCP); without one the container must stay up (and pass its image's `HEALTHCHECK`). Aethera only switches traffic once it passes: the old version keeps serving until then, and a failed deployment starts the old one again even when the application has to be recreated.
   - **Auto deploy**: Build tab, Webhook section: copy the URL and secret into the repository's webhook settings (GitHub: content type `application/json`, push events).
4. **Verify under the temporary hostnames** before touching DNS: open each application, check the Deployments page for a green pipeline, and watch Logs for startup errors.

Things Coolify does that you may rely on and that need a decision:

- **Docker Compose applications**: choose the compose source *Git repository* and give the path of the file in it (default `docker-compose.yml`); Aethera reads it from the repository on every deployment, so the file in Git is the source of truth, and `build:` services are built from the repository too. Pasting the file into the application is still possible for a file that is not in Git. Each compose service can have its own domains. Coolify files often need three changes: remove `traefik.*` labels (give the service a domain in Aethera instead); in a file read from Git, do not publish ports below 1024 or Aethera's own (2375, 2376, 5080, 9443); and do not point a volume or network at a hand-made Docker name with `name:` (an existing one that the project did not create is refused: let Aethera create it and copy the data into it). The application's environment variables are available to the file's `${VAR}` interpolation; reference them with `environment:` or `env_file:` for the containers to see them.
- **Private registries**: Registries > New, then pick the registry in the application.
- **Scheduled tasks / cron**: a task runs a command inside the workload's container on a cron schedule (Scheduled tasks tab, history with logs, email on failure). A cron on the host that runs `docker exec` maps directly to it.
- **Backups to S3**: set up a destination and a schedule per service (see [backups.md](backups.md)) before the cut-over, so the first scheduled backup of the new services exists before you switch DNS.
- **Prometheus configuration**: the template starts Prometheus with its default configuration. Mount your `prometheus.yml` (a bind mount of a file you place on the server, administrator role) or edit the service's command. Bind mounts are only allowed **under `/var/lib/aethera`** on the server (for example `/var/lib/aethera/prometheus/prometheus.yml`); any other host path is refused when the deployment starts; Grafana's data sources and dashboards are in its volume, so copy that volume (below) rather than rebuilding them.

## 3. Copy the data (the cut-over window)

This is for two servers. On the same server, *Move the databases and volumes* above does it.

Do a **rehearsal** with a copy first, to know how long it takes, then repeat it for real. For each stateful service, stop writes (stop the applications that use it in Coolify, or put them in maintenance), copy, restore, start the Aethera applications.

### PostgreSQL

On the Coolify server (use the container name from `docker ps`):

```bash
docker exec -t <coolify-postgres> pg_dump -U <user> -d <database> --format=custom --no-owner > turnone.dump
scp turnone.dump root@aethera-server:/root/
```

On the Aethera server (the service's container is named after the service, `docker ps` shows it):

```bash
docker exec -i <aethera-postgres> pg_restore -U <user> -d <database> --no-owner --clean --if-exists < /root/turnone.dump
```

Create the role and database first if the dump needs them (the template starts PostgreSQL with the user `postgres`, the database `app` and a generated password (Environment tab); use those, or create more with `psql`). A dump is portable across versions upward (restore a 16 dump into 17); never downward.

### Redis

If it is only a cache, skip it and let it warm up. If it holds data: `docker exec <redis> redis-cli -a "$REDIS_PASSWORD" --rdb /data/dump.rdb`, copy `dump.rdb` into the Aethera service's data volume while the service is stopped (`docker run --rm -v <volume>:/data -v $PWD:/src alpine cp /src/dump.rdb /data/dump.rdb`), then start the service.

### MongoDB

Dump everything to one compressed archive on the Coolify server (use the container name from `docker ps`; add `--db <name>` for a single database):

```bash
docker exec <coolify-mongo> mongodump --username <user> --password '<password>' --authenticationDatabase admin --archive --gzip > turnone.archive.gz
scp turnone.archive.gz root@aethera-server:/root/
```

Restore it into the Aethera service (the template creates the user `admin` with a generated password: Environment tab, reveal needs an administrator). `--drop` replaces collections that already exist, so a rehearsal can be repeated:

```bash
docker exec -i <aethera-mongo> mongorestore --username admin --password '<password>' --authenticationDatabase admin --archive --gzip --drop < /root/turnone.archive.gz
```

Then point the applications at `mongodb://admin:<password>@mongodb:27017/<database>?authSource=admin` (or a dedicated user you create with `mongosh`). Restore into the same major version or a newer one, never an older one, and keep the old Mongo stopped for writes between the dump and the switch. For a database that must stay online during the copy use a replica set instead of dumps; that is outside this guide.

### InfluxDB, Grafana, other volumes

Stop the container on the old side, copy the volume, and mount it into the new service:

```bash
# old server: archive the volume
docker run --rm -v <old-volume>:/data -v $PWD:/out alpine tar czf /out/volume.tgz -C /data .
# new server: unpack into the volume of the Aethera service (stopped)
docker run --rm -v <aethera-volume>:/data -v $PWD:/in alpine sh -c 'cd /data && tar xzf /in/volume.tgz'
```

The service's Storage tab lists its volumes; `docker volume ls` on the server shows their Docker names. For InfluxDB 2 prefer `influx backup` / `influx restore` when the version differs, and keep the template's initial setup variables consistent with the data you restore (the init variables only apply to an empty data directory).

## Cloudflare

If the domains are on Cloudflare (as Turn One's are):

- **Certificates before the switch: DNS-01.** Create an API token with the permission *Zone > DNS > Edit* for the zones involved (nothing broader) and add it in Aethera as a Cloudflare DNS provider (Domains). Aethera then proves domain ownership with a TXT record instead of by answering on port 80, so it can issue the certificates (also wildcards such as `*.example.com`) **while DNS still points at Coolify**: HTTPS works on the first request after the switch. Without a provider Aethera uses HTTP-01, which needs DNS to point at the new server first.
- **The orange cloud (proxied) is fine.** Aethera's DNS check understands Cloudflare's proxy: a proxied record resolves to Cloudflare addresses, not to your server, and is accepted as such. Keep proxying on if you want it; keep it grey while you rehearse so the check sees the server's real address.
- **SSL/TLS mode must be *Full (strict)*.** *Flexible* talks plain HTTP to the origin, which Aethera redirects to HTTPS: an endless redirect loop. *Full* without strict would accept any certificate. With a certificate issued by Aethera (Let's Encrypt) Full (strict) just works.
- Aethera does not create or change DNS records itself in this release: add the records (or change the existing ones) in Cloudflare yourself, as in step 4.

## 4. Switch DNS

1. Lower the TTL of the production records a day before.
2. Point each hostname at the Aethera server. Aethera issues the certificate with the first request (HTTP-01), so DNS must already point at it; if you must avoid a window without HTTPS, keep the Coolify certificate serving until Aethera's has been issued (the Domains page shows the DNS state per domain).
3. Watch Dashboard, Deployments and Logs. Check each application end to end (login, a write, a background job).
4. Keep Coolify and its data untouched for a week. It is the rollback: point DNS back and, if writes happened on Aethera in the meantime, dump them back the same way as above.

## 5. After the cut-over

- Remove Coolify once you are sure: on the same server with *Remove Coolify* (above), on another one by deleting that server.
- Turn on what Aethera does for you: automatic deploys from the repositories, the weekly prune, daily backups of Aethera's own database (copy `/data/backups` off the machine), and release notifications (Settings > System).
- Check that the scheduled backups of every service ran and, once, **restore one into a new service** to prove the chain works ([backups.md](backups.md)). Keep the master key (`/opt/aethera/.env`) with them: backups are encrypted with a key derived from it.
- Add an API token with the scopes your CI needs (Settings > API tokens), instead of sharing a login.

## Checklist

- [ ] Inventory complete, secrets stored safely
- [ ] Aethera installed on a new server, `.env` backed up
- [ ] Services created and reachable by name from the applications
- [ ] Applications deployed under temporary hostnames, pipelines green, logs clean
- [ ] Webhooks configured, a test push deployed
- [ ] Cloudflare: DNS-01 token added, SSL mode Full (strict), certificates issued before the switch
- [ ] Backup destination and schedules set; one backup restored into a new service
- [ ] Rehearsal of the data copy timed and verified
- [ ] TTLs lowered, cut-over window announced
- [ ] Data copied, applications switched, DNS changed
- [ ] Verified end to end; Coolify left untouched for a week as the rollback
