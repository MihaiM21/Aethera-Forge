# ADR 0016: Web terminal in containers

- Status: accepted
- Date: 2026-12-24
- Scope: an interactive shell in a workload container: the session protocol, the agent's limits and target policy, the administrator-only WebSocket, audit without recording
- Related: amends [ADR 0002](0002-agent-communication.md), extends [ADR 0010](0010-backups-notifications-tasks.md)

## Context

Looking inside a running container (a failed migration, a missing file, `rails console`) needed SSH to the server and `docker exec`. That
gives a person the whole host to look at one container, and leaves no trace in Aethera.

ADR 0002 says the agent executes typed, allowlisted commands and never an arbitrary shell. That rule protects the **host**: a compromised
control plane must not become a root shell on every server. ADR 0010 already allows running a program *inside a workload container*.
An interactive shell in that same place stays within the same boundary; the interactivity is what needs its own decision.

## Decision

A terminal is a **session**, not a command (`proto/aethera/agent/v1/terminal.proto`): open, input, resize, acknowledge and close go
from the control plane to the agent; output and exit come back on the same stream. It has no result, idempotency key or deadline.

**The agent** (`internal/terminal`, capability `terminal.v1`):

- names a container and a window size from the request, nothing else. It chooses the program (`bash`, else `sh`); the control plane
  cannot send a command line, an environment, a user or a working directory;
- applies the same target policy as `container.exec`: the container must run, be managed by Aethera for a workload, and be neither the
  proxy nor the agent;
- allows 5 sessions per server, closes one after 15 minutes without a keystroke or 4 hours in total, and closes all of them when its
  stream to the control plane ends;
- stops reading the shell once 256 KiB of output is unacknowledged, so a slow browser slows the program down instead of filling memory;
- refuses every terminal with `disable_terminal: true` in `agent.yaml`. The setting is on the server, out of the control plane's reach.

**The control plane** exposes `GET /hubs/terminal/{workloadId}?container=&columns=&rows=` as a WebSocket (binary frames: terminal bytes;
text frames: `resize` from the browser, `ready` and `exit` to it):

- administrators only; API tokens need the `admin` scope;
- under `/hubs`, so the existing origin check refuses a cookie handshake from another origin, including a deployed application on a
  sibling subdomain (cross-site WebSocket hijacking);
- the container must be one of the workload's current deployment, and the workload one of the caller's organization;
- only the agent stream a session was opened on may write to it; at most 5 open terminals per user;
- access is rechecked every 30 seconds: signing out, revoking the token or losing the role closes the terminal;
- `terminal.opened` and `terminal.closed` (workload, container, server, duration) are audited. **Input and output are not recorded or
  logged**: they routinely contain secrets.

## Consequences

- An administrator can read any secret a container has. They already could, by deploying a command that prints it.
- The shell runs as the image's user, often root inside the container. It does not leave the container's namespaces; a workload that was
  given host access (which the agent's policy restricts) keeps it.
- Images without a shell (distroless, `scratch`) have no terminal.
- Servers managed over SSH only, without an agent, have no terminal.
- One API instance, as for agent sessions (ADR 0002): a second one would need the same registry.
- Docker has no way to kill an exec. Closing sends Ctrl-C and Ctrl-D and kills the process tree where the agent can see it; a program
  that ignores both, on a host where the agent cannot, lives until the container restarts.
