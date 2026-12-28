# ADR 0022: Removing Coolify

- Status: accepted
- Date: 2026-12-28
- Scope: taking Coolify off a server after everything has moved to Aethera
- Related: the last step after [ADR 0019](0019-moving-applications-one-by-one.md), [ADR 0020](0020-moving-data-from-coolify.md) and [ADR 0021](0021-taking-over-ports-80-and-443.md)

## Context

After the takeover of the ports, Coolify's stopped containers, its own services, the bridges and every old volume are still on the server. They use
memory and disk, and Coolify may start something again. Until they are gone each of them is also a way back. Coolify's own uninstall instructions
delete everything at once, volumes included, and know nothing about what moved.

## Decision

**Three steps, each asked for and confirmed by itself** (`/servers/{id}/coolify`), and each harder to undo than the one before:

1. *Containers and networks.* No volume, folder or image is deleted. After this nothing can go back to Coolify.
2. *Volumes*, by name. A volume whose data was not copied to Aethera is archived first, Coolify's own database included.
3. *Archives*, the last copy. Only possible when the volumes are gone.

Every step needs the server's name as confirmation, like everything else that destroys data.

**What belongs to Coolify is recognised, not assumed.** Its own containers have fixed names, those of its applications the label `coolify.managed`, and
the proxy of a public database the name of a known one. Everything else is left alone, also when its name begins with "coolify". A volume or network
that another container uses stays, and the page says who uses it.

**What would be lost has to be named.** Each application, service and database of Coolify is judged:

| State | Meaning |
|---|---|
| *moved* | it runs in Aethera, with its data |
| *idle* | stopped, without data |
| *active* | it runs only in Coolify, or not in Aethera at the moment, or Coolify started it again after its data was copied |
| *unmoved* | stopped, with data that is not in Aethera |

The last two are refused unless the request lists them one by one (`discard`). There is no "remove everything". The job looks again before it touches
anything: a database that Coolify started between the question and the job is not removed.

**Nothing goes while Coolify's proxy has ports 80 and 443.** Every site would go offline with it.

**Coolify itself goes first**, so that it does not start its applications again, and its proxy last. Containers of Aethera that stood in Coolify's
networks for their copies are taken out of them. Applications in Aethera do not need those networks: they reach a moved database through the network
of their environment, by its former name, and that name stays.

**Volumes and archives are written down** (`coolify_leftovers`). Without the containers nothing on the server says whose a volume was, so the list is
made before they go. Only volumes on that list can be deleted, whatever a request names. The archives are listed when they are made.

## Consequences

- Checked by `deploy/handover-e2e.sh`: while Coolify is removed, visitors and a client of the database notice nothing. Afterwards everything starts again
  and is deployed again without it.
- Bind mounts are never deleted. The page lists the folders; `/data/coolify` is up to the administrator.
- So is Coolify's SSH key in `/root/.ssh/authorized_keys`. The agent changes no files outside its own folder.
- Images stay until the next cleanup of unused images (Servers > Settings > Maintenance).
