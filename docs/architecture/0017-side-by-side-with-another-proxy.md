# ADR 0017: Running next to another platform on the same server

- Status: accepted
- Date: 2026-12-27
- Scope: installing Aethera on a server where another platform (Coolify) already holds ports 80, 443 and 8080; the host ports of Aethera's proxy and of its UI, and how they change later
- Related: extends [ADR 0009](0009-packaging-and-self-ops.md) and [ADR 0011](0011-automatic-domains-and-first-try-deploys.md)

## Context

Moving from Coolify needed a second server. On the same one, Aethera could not come up: its proxy always published 80 and 443, which
Coolify's proxy holds, and its UI defaulted to 8080, which Coolify's Traefik publishes as well. The migration guide therefore said to stop
Coolify's proxy first, which takes every site down.

A migration without downtime needs both platforms running until the last site has moved, and one short, reversible step at the end.

## Decision

**The proxy's host ports are a property of the server** (`servers.proxy_http_port`, `servers.proxy_https_port`; empty = 80 and 443).

- `ProxyEnsure` carries `http_port` and `https_port`. Inside the container the entry points stay on 80 and 443: only the published ports
  move, so routes, labels and certificates are the same before and after.
- An agent that knows the fields advertises `proxy.ports`. The control plane sends other ports only to such an agent. An older one would
  ignore the fields and try 80 and 443.
- The agent checks that a new port is free **before** it touches the running proxy, and names the container that holds it. If the new
  container still does not start, the proxy goes back to the ports it had.
- `PUT /servers/{id}/proxy/ports` applies first and saves only what worked. A refused change leaves the old proxy serving and the stored
  ports as they were.

**Certificates.** Let's Encrypt's HTTP-01 challenge always comes in on port 80. While the proxy is not on 80, its configuration leaves the
HTTP-01 resolver out: every attempt would fail and count against Let's Encrypt's limit. DNS-01 (Cloudflare) keeps working. Containers keep
the label that names the resolver, so certificates are requested once the proxy is on port 80, without a redeploy.

**The UI's host port** is changed by the updater container, the only part that may touch the compose project:

- the control plane writes `port-request.json` into the shared folder, the updater answers in `port-status.json` (the update protocol of
  ADR 0009, with its own files, so an update and a port change cannot be mistaken for each other);
- the updater proves the port is free by publishing it from a throw-away container, writes it to the `.env`, recreates the control plane
  and waits for `/ready`. If that fails, the old `.env` and port come back;
- an updater that can do this writes `port.v1` into its `alive` file; without it the UI shows the host command, `aethera port <n>`.

The agent gateway's port (9443) is not changed this way: the agents of other servers have it stored.

**The installer** looks at which ports are taken on a new installation. It picks a free port for the UI, and other ports for the proxy when
80 or 443 is held. A port given explicitly is used or refused, never replaced. Running the installer again keeps the ports in the `.env`.

## Consequences

- Aethera and Coolify run side by side. Their Traefik instances see each other's containers through Docker but use different entry point
  names (`web`/`websecure`, `http`/`https`), so neither serves the other's routes. With Caddy as Coolify's proxy there is nothing to
  confuse: it reads `caddy` labels only, which Aethera never sets.
- While the proxy is on other ports, a site on it is reached with the port in the address (`https://app.example.com:18443`), and HTTPS uses
  a self-signed certificate unless the domain uses DNS-01. An HTTP request redirected to HTTPS goes to port 443, the other platform.
- Moving the traffic of a domain and taking over 80 and 443 at the end are separate decisions; this one only makes them possible.
- Changing a port does not open it in a firewall.
- **The scheduled cleanup spares the others.** Docker does not say whose an unused image, an empty network or the build cache is, and Coolify's
  rollback is an unused image. While a server has a container, running or not, that is not Aethera's, the weekly cleanup removes only what is
  known to be its own: images with its labels, of its compose projects, of its deployments or of its releases, and empty `aethera-env-*`
  networks. The build cache is shared, so it stays. A cleanup that an administrator starts with chosen scopes does what was chosen. The agent's
  disk guardrail (92 % full) still removes untagged images and the build cache, whoever they belong to: a full disk stops everybody.
