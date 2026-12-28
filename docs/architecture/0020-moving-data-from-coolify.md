# ADR 0020: Moving databases and volumes from Coolify

- Status: accepted
- Date: 2026-12-27
- Scope: taking over a database, or an application that keeps files, with its data, on the server where its Coolify copy runs
- Related: extends [ADR 0018](0018-importing-databases-and-services.md) and [ADR 0019](0019-moving-applications-one-by-one.md); uses the archives of [ADR 0010](0010-backups-notifications-tasks.md)

## Context

An imported database starts with an empty volume. Two servers cannot write to one data directory, so unlike the visitors of an application, a
database cannot move without a stop. The stop should be short, no acknowledged write may be lost, whatever connects must go on finding the
database, and a move that does not work must end with Coolify's copy running as before.

## Decision

**The move is a deployment** (`POST /services/{id}/handover/switch`, and the same path of an application whose copy has volumes). The container
must not run before its volume is filled, and Docker fixes published ports when a container is created, while Coolify's copy still holds them.
A deployment that takes over does, between the image and the container:

1. While Coolify's copy works: create the volumes here, archive them, check the free disk space. Archiving a volume that is still empty proves that
   this server can do it. A volume that has data from an earlier move keeps an archive of it.
2. Write down which containers will be stopped (`workloads.former_containers`).
3. Stop them: first what has no data, then what has. A database gets 120 seconds to finish, an application 30.
4. Archive each volume and unpack the archive here. The archive is encrypted like every backup, its checksum is checked before it is unpacked, and
   the number of bytes afterwards.
5. Set `workloads.data_moved_at`. A job that is taken up again after a crash does not copy a second time over data that is in use.

**Coolify's volumes are only read.** They and the stopped containers are the way back. The archive is the backup that survives them: it stays on
the server, in `/var/lib/aethera/backups/coolify`.

**A failure gives everything back.** When the deployment does not reach *running*, for any reason, the containers written down in step 2 are
started again. If that is impossible too (the server cannot be reached), the state is *unfinished*, and both buttons work.

**Names.** The database here answers to the former name in its environment. It also joins every other network its Coolify copy was in, under the
same name: applications that are still in Coolify, or in another environment here, go on using their connection strings. New deployments on
either side keep this up. While Coolify's copy has the data, a copy here that was deployed anyway does not get the name.

**Ports.** What Coolify publishes for the database, directly or with its own nginx (`<id>-proxy`), is published here instead and becomes part of the
service's configuration. `publishPorts: false` leaves it closed. This changes ADR 0018 only for the move: the import itself still opens nothing.

**Visitors of an application wait.** The bridge of ADR 0019 is started with `--hold`: it accepts connections and passes them on when the application
here answers, for up to 30 minutes. A visitor who leaves meanwhile is dropped, so that a form is not sent twice. The hold ends with the first
connection that got through. Afterwards the bridge refuses at once when the application is down, as before.

**Redis** is asked first whether it keeps an append-only file. The template here starts with one, and Redis then ignores a snapshot: the data would
seem gone. Coolify's default has it; without it the move is refused before anything is touched.

**What cannot be copied** is said and needs `leaveData`: folders of the server, and volumes without a counterpart here. Anonymous volumes are
ignored when nothing here has their path.

**The way back** (`.../handover/revert`) starts Coolify's copy on the data it had. What was written here since the switch stays here. The next
switch copies again, and archives what was here first.

## Alternatives

- *Mount Coolify's volume here.* No copy and the shortest stop, but then there is one set of files: no way back after the new container wrote to it,
  and a volume that Coolify deletes together with the resource.
- *Dump and restore.* Works across versions, but the image is the same here, and it is slower and different for each engine.
- *Replication.* No stop at all for PostgreSQL and MongoDB, but it needs settings and users in databases that are in use. Too much for data that is
  copied in seconds.

## Consequences

- Checked by `deploy/handover-e2e.sh` with two clients that write all the time: every acknowledged row is there after the move, after a move that
  failed and after the way back.
- The stop lasts as long as the archive and the unpacking take; the log of the job says how long it was. Applications get connection errors
  meanwhile and have to connect again, as after a restart of the database.
- A move that fails because the database does not come up here takes until its health check gives up (about a minute and a half for PostgreSQL). Coolify's
  copy is down until then.
- For a while the server needs up to twice the size of the data. The archives are not removed automatically.
- Visitors behind another proxy only wait as long as that one does (Cloudflare gives up after 100 seconds).
- Background jobs of an application that was deployed here before the switch ran against its empty volume.
- A compose application has to be deployed here once before its data can move: only then are the names of its volumes known.
- Coolify does not know about any of this. Starting the old database there again gives two databases one name. The page warns about it.
