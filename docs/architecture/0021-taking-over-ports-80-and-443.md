# ADR 0021: Taking over ports 80 and 443

- Status: accepted
- Date: 2026-12-27
- Scope: exchanging ports 80 and 443 between Coolify's proxy (Caddy) and Aethera's, in both directions, with the certificates and without refusing a visitor
- Related: completes [ADR 0017](0017-side-by-side-with-another-proxy.md) and [ADR 0019](0019-moving-applications-one-by-one.md)

## Context

After the applications have moved, their visitors still come in through Coolify's proxy. Before Coolify can go, Aethera's proxy needs ports 80 and
443. Two containers cannot publish one port. Stopping one proxy and starting the other leaves the ports without a listener: measured in a lab with
12 busy clients, 72 requests were refused in about a second. The new proxy would also have no certificates. It would ask Let's Encrypt for all of
them at once, at the moment the visitors arrive.

## Decision

**A third proxy covers the exchange.** One command to the agent (`ProxyEnsure.takeover`) does all of it, because half of it must not depend on a
connection to the control plane:

1. An interim Traefik starts with the final configuration and Coolify's certificates. Every site is asked for on it and on Coolify's proxy. A site
   that works there and not here ends the takeover, with nothing changed.
2. New connections are redirected to the interim proxy. Coolify's proxy finishes the requests it has, for up to 30 seconds, and stops. Nobody waits
   for it.
3. Aethera's proxy starts on 80 and 443, and every site is asked for again. Then the redirection ends, and the interim proxy finishes and goes.

Two seconds pass before a proxy that gets no new connections is stopped. The kernel accepts connections before the program does, and those in its
queue would be reset (one to four in an exchange, before this pause was added).

After a failure in step 3 Coolify's proxy is started again before the redirection ends. The way back is the same exchange with the roles swapped.

**The redirection is two nftables tables of the agent's own** (`aethera_takeover`, `aethera_takeover_hold`). Docker's rules are not touched.

- A rule ahead of Docker's own sends new IPv4 connections for the two ports to the interim container. It only matches packets addressed to the
  server itself, so traffic between containers is left alone.
- What ends in a program on the server (loopback, and IPv6, for which Docker uses a userland proxy) cannot be sent to a container that way. The first
  packet of such a connection is dropped, and the client sends it again after a moment: a wait of a few seconds instead of a refusal.
- The ports are elements of a set with a timeout of 5 minutes. If the agent dies half way, the kernel removes the redirection by itself.

**Certificates are copied on the server.** The agent reads Caddy's store out of the container and writes the certificates into Traefik's
(`acme.json`), where Traefik renews them like its own, 30 days before they end. Keys never reach the control plane, which only gets names and
dates. Expired certificates and those of Caddy's internal authority are left out, and one that lasts longer is never replaced. The agent knows the
container and the path of the platform "coolify"; no command can name others.

**What is ready is read from the labels** (`GET /servers/{id}/proxy/takeover`). For each address Coolify's proxy serves:

- *ready*: the live deployment of its application here has the address;
- *prepare*: the application has moved, but was imported without its domains. `POST .../prepare` adds them, with port, path, path stripping and
  redirect as Coolify had them, and deploys the running version again;
- *coolify*: it would stop working. That needs `leaveSites`.

An application that runs here on an empty volume, while its data is still in Coolify, counts as *coolify*.

**Bridges and guards stay** until Coolify is removed. They cost about 5 MB each, and they are what makes giving the ports back work at once. While
Aethera has the ports, a single application cannot go back to Coolify, because no visitor would reach it there.

**A bridge waits up to 30 seconds** for an application that was there before (`--grace`), so the deployment that adds an address, and every other one
while Coolify's proxy is in front, does not show visitors an error while the container is replaced.

## Alternatives

- *Stop one, start the other.* About a second of refused connections, more with a slow start, and no way to try the sites first.
- *Only hold new connections during the exchange.* Simpler, but everybody waits until the old proxy has finished its longest request.
- *Aethera's proxy in front of Coolify's, or behind it, for good.* One of the two platforms would never go away.
- *New certificates from Let's Encrypt.* Limited per week and domain, and the first visitors would see a warning.

## Consequences

- Checked by `deploy/handover-e2e.sh` with visitors from outside and from the server itself. In six takeovers and six ways back no request failed, no
  connection was cut and every visitor saw the same certificate. Visitors from outside noticed no delay; programs on the server waited up to 5
  seconds. IPv6 takes the same path as those, and was not measured by itself.
- Connections that last longer than 30 seconds (websockets, long downloads) are cut when the proxy they run through stops. Browsers reconnect
  websockets when the application's code does.
- HTTP/3 ends: Caddy offers it, Aethera's proxy does not. Browsers go back to HTTP/2 by themselves.
- Caddy compresses answers, Aethera's proxy passes on what the application sends.
- The server needs nftables, and the agent CAP_NET_ADMIN, which it has for the private network. Without them the takeover is refused and nothing changes.
- A tunnel or program that connects to the container `coolify-proxy` by name is not redirected.
- Coolify may try to start its proxy again. The ports are taken, so it fails, but the proxy should be stopped in Coolify too.
