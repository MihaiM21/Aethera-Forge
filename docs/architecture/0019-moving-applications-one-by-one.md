# ADR 0019: Moving applications from Coolify one at a time

- Status: accepted
- Date: 2026-12-27
- Scope: sending the visitors of one imported application to Aethera and back on the same server, while Coolify's proxy keeps ports 80 and 443
- Related: extends [ADR 0017](0017-side-by-side-with-another-proxy.md) and [ADR 0018](0018-importing-databases-and-services.md)

## Context

Coolify and Aethera run side by side, and an imported application runs in both. Until the last application has moved, Coolify's proxy holds
ports 80 and 443 and the certificates, so it has to pass the visitors of a moved application on. The move must lose no request, must be
possible for one application at a time, and must be easy to undo.

Coolify's Caddy (`caddy-docker-proxy`) builds its configuration from container labels. Containers that describe the same site are merged into
one site with several upstreams, which is how Coolify itself deploys without downtime.

## Decision

**A bridge container stands in for the application.** It carries the Caddy labels of the Coolify container, joins the same network, and
forwards TCP connections to the application in Aethera by its name in the environment's network. Caddy sees one more upstream. The forwarder is
`aethera-agent bridge`, from the agent's image: no other image is needed, and headers, client addresses and websockets pass untouched. A new
deployment in Aethera is picked up by itself, because the name is resolved for every connection.

**A guard container takes Coolify's own copies out of rotation.** It has labels only: an active health check for the same site, on a port that
only the bridge answers. Caddy finds Coolify's copy unhealthy within a second and stops sending it requests while it still runs, so requests
in progress finish. The guard stays, so a copy that Coolify starts again (after a push) gets no visitors either.

**A switch** (`POST /applications/{id}/handover/switch`, a job) goes in this order:

1. ask the application in Aethera directly; one that does not answer is refused before a visitor can reach it;
2. start the bridge, and send requests through the proxy until one arrives;
3. start the guard, and check the site, which now only Aethera serves;
4. only then stop Coolify's containers. They are kept.

A failure before step 4 removes the guard and the bridge. Coolify's copy was never touched.

**The way back** (`.../handover/revert`) starts Coolify's containers and waits until they are healthy. The guard is replaced by its opposite: a
check on the application's own port that asks for the answer Coolify's copy just gave. The bridge fails it as soon as it stops accepting, so it is
out of rotation before it goes. Without this about one request in 50,000 was lost under load: Caddy forgets that the bridge refused a connection
when it loads a new configuration, and tries the address once more after it is gone.

**Docker is the record.** The state is read from the containers (`aethera.handover` labels), so it cannot disagree with the server.

**Databases stay where they are.** A deployment of an imported application looks for Coolify containers that its variables name and attaches
them to the environment's network, without a restart. A database that already runs in Aethera is never shadowed by its old container.

**Host ports of a compose file can be left unpublished** (`compose.publishPorts`, off for imported applications). Coolify's copy holds them, and
a file in a repository cannot be edited for the move.

**What is refused:** an application that is not deployed here, and one without visitors or data. One whose Coolify copy keeps data in volumes is
moved together with it ([ADR 0020](0020-moving-data-from-coolify.md)).

## Consequences

- Measured with continuous https requests on new and kept connections, no request failed in either direction (`deploy/handover-e2e.sh`).
- Caddy loads a new configuration about three times during a switch and five times on the way back. Each time it can reset a connection that is
  being opened at that moment. That is its own behaviour, at every deployment in Coolify as well: 1 to 3 connections in 34 reloads at 1,700
  requests a second, measured without Aethera.
- Between the deployment here and the switch both copies run, so background jobs run twice. The page says so.
- Each moved container costs two small containers (about 5 MB of memory each) until Aethera takes ports 80 and 443 over.
- Behind Coolify's Traefik there is no bridge: Traefik refuses containers of one service whose settings differ, so nothing can take the old copy
  out of rotation. Those applications move together when the ports are taken over.
- Certificates stay with Coolify's proxy until then.
- Coolify does not know about any of this. It shows the application as stopped, and its automatic deployments should be switched off.
- A failure inside the bridge's connection to the application (a container that is just being replaced) is answered by Caddy with 502, as a
  failure of the application itself would be.
