#!/usr/bin/env bash
# End to end check of ADR 0019 on a throw-away "host" (Docker-in-Docker): two applications move from Coolify to Aethera on the same server,
# one at a time, while visitors keep using them.
#
#   bash deploy/handover-e2e.sh
#
# The host runs what Coolify 4.7 with Caddy runs: coolify-proxy (caddy-docker-proxy) on 80 and 443, an application of one container, a compose
# stack of two that publishes host ports, and a database the application uses. What it proves:
#   1. both are imported and deployed next to their running copies, although the compose file asks for host ports that are taken
#   2. the application here reaches the database that still runs in Coolify, under the name its variables have
#   3. in a switch and on the way back no request fails (https, new and kept connections, both sites), and the old copy is stopped last.
#      Connections that Caddy itself resets are counted apart: it does that now and then whenever it loads a configuration, also when an
#      unrelated container starts (1 to 3 in 34 reloads at 1,700 requests a second, without Aethera). Trouble behind Caddy, which is what a
#      switch could cause, always reaches the client as a 502 or 503.
#   4. an application that does not answer here is refused before a visitor reaches it
#   5. a copy that Coolify starts again gets no visitors
#
# Needs Docker. Builds the images from this checkout unless E2E_SKIP_BUILD=1. E2E_KEEP=1 leaves the host container running.
set -euo pipefail
export MSYS_NO_PATHCONV=1

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WROOT="$(cd "$ROOT" && { pwd -W 2>/dev/null || pwd; })"
V="${E2E_VERSION:-0.9.0}"
DIND="aethera-handover-e2e"
EMAIL="owner@e2e.test"
CADDY="lucaslorentz/caddy-docker-proxy:2.8-alpine"
APP=q0a1examplesingle0000001        # identifiers as Coolify makes them
STACK=aka1examplestack00000001
DB=nca1exampledatabase00001

ok() { printf '[ ok ] %s\n' "$*"; }
info() { printf '[ .. ] %s\n' "$*"; }
D() { docker exec "$DIND" "$@"; }
dsh() { docker exec "$DIND" bash -c "$1"; }
jq() { docker exec -i "$DIND" jq "$@"; }
fail() {
  printf '[fail] %s\n' "$*" >&2
  { D docker ps -a --format '{{.Names}} {{.Image}} {{.Status}}'; dsh 'tail -n 12 /tmp/load.* 2>/dev/null'; for c in $(D docker ps -a --format '{{.Names}}' | grep -E '^aethera-(bridge|guard|agent)|^coolify-proxy'); do echo "---- $c"; D docker logs --tail 12 "$c"; done; } 2>&1 | cut -c1-280 >&2 || true
  exit 1
}
cleanup() { [ "${E2E_KEEP:-}" = 1 ] || docker rm -f -v "$DIND" >/dev/null 2>&1 || true; }
trap cleanup EXIT
wait_for() { # wait_for <what> <seconds> <bash snippet run on the host>
  local _
  for _ in $(seq 1 "$2"); do if dsh "$3" >/dev/null 2>&1; then return 0; fi; sleep 1; done
  fail "timed out waiting for $1"
}

# ---------------------------------------------------------------------------------------------------------------- images and host
if [ "${E2E_SKIP_BUILD:-}" != 1 ]; then
  info "building the images"
  for c in control-plane agent updater; do
    docker build -q -f "$WROOT/deploy/docker/Dockerfile.$c" --build-arg "VERSION=$V" -t "aethera-local/$c:$V" "$WROOT" >/dev/null
  done
fi
TRAEFIK="$(sed -n 's/.*DefaultVersion = "\(.*\)"/traefik:\1/p' "$ROOT/src/agent/internal/proxy/proxy.go")"
images=(postgres:17 redis:7 traefik/whoami:v1.11 "$TRAEFIK" "$CADDY" "aethera-local/control-plane:$V" "aethera-local/agent:$V" "aethera-local/updater:$V")
for image in "${images[@]}"; do docker image inspect "$image" >/dev/null 2>&1 || docker pull -q "$image" >/dev/null; done
docker rm -f -v "$DIND" >/dev/null 2>&1 || true
docker run -d --privileged --name "$DIND" -e DOCKER_TLS_CERTDIR= docker:27-dind >/dev/null
for _ in $(seq 1 60); do D docker info >/dev/null 2>&1 && break; sleep 1; done
D apk add --no-cache bash curl openssl coreutils jq python3 >/dev/null
docker save "${images[@]}" | docker exec -i "$DIND" docker load >/dev/null
docker cp "$WROOT/deploy" "$DIND:/deploy" >/dev/null

# ---------------------------------------------------------------------------------------------------------------- Coolify
# Caddy's own certificates (local_certs): the names are not real, and nothing may ask Let's Encrypt for them.
dsh "mkdir -p /dyn && printf '{\n  local_certs\n}\nimport /dynamic/*.caddy\n' > /dyn/Caddyfile
docker network create coolify >/dev/null && docker network create $STACK >/dev/null
docker create --name coolify-proxy --network coolify -p 80:80 -p 443:443 -e CADDY_DOCKER_POLLING_INTERVAL=5s -e CADDY_DOCKER_CADDYFILE_PATH=/dynamic/Caddyfile \
  -v /var/run/docker.sock:/var/run/docker.sock:ro -v /dyn:/dynamic $CADDY >/dev/null
docker network connect $STACK coolify-proxy && docker start coolify-proxy >/dev/null"
# site <name> <network> <uuid label> <domain> <port> <docker args...>: a container with the labels Coolify writes for Caddy
cat <<'EOF' | docker exec -i "$DIND" bash -c 'cat > /usr/local/bin/site && chmod +x /usr/local/bin/site'
#!/bin/bash
name=$1 net=$2 id=$3 domain=$4 port=$5; shift 5
docker run -d --name "$name" --network "$net" -l coolify.managed=true -l "$id" -l coolify.pullRequestId=0 -l "caddy_ingress_network=$net" \
  -l "caddy_0=http://$domain, https://$domain" -l caddy_0.header=-Server -l "caddy_0.try_files={path} /index.html /index.php" \
  -l "caddy_0.handle_path.0_reverse_proxy={{upstreams $port}}" -l caddy_0.handle_path.0_reverse_proxy.stream_close_delay=24h \
  -l "caddy_0.handle_path=/*" -l "caddy_0.encode=zstd gzip" "$@" >/dev/null
EOF
dsh "site $APP-124904 coolify coolify.applicationUuid=$APP one.test 3000 traefik/whoami:v1.11 --name coolify --port 3000
site client-$STACK $STACK coolify.serviceUuid=$STACK two.test 3000 -p 127.0.0.1:3000:3000 traefik/whoami:v1.11 --name coolify --port 3000
site api-$STACK $STACK coolify.serviceUuid=$STACK api.test 5271 -p 5270:5271 traefik/whoami:v1.11 --name coolify --port 5271
docker run -d --name $DB --network coolify -l coolify.managed=true -e POSTGRES_USER=t1 -e POSTGRES_PASSWORD=secret -e POSTGRES_DB=app postgres:17 >/dev/null"
for s in one two api; do wait_for "$s.test" 40 "curl -fsSk -m 2 --resolve $s.test:443:127.0.0.1 https://$s.test/ | grep -q 'Name: coolify'"; done
ok "Coolify's proxy serves one.test, two.test and api.test"

# Its API, for the import.
docker exec -i "$DIND" sh -c 'cat > /tmp/coolify.py' <<PY
import json
from http.server import BaseHTTPRequestHandler, HTTPServer
COMPOSE = """services:
  client:
    image: traefik/whoami:v1.11
    command: ["--name", "aethera", "--port", "3000"]
    ports: ["127.0.0.1:3000:3000"]
  api:
    image: traefik/whoami:v1.11
    command: ["--name", "aethera", "--port", "5271"]
    ports: ["5270:5271"]
"""
A = {
    "projects": [{"id": 1, "uuid": "p1", "name": "Hub"}], "projects/p1/environments": [{"id": 10, "name": "production"}], "databases": [],
    "applications": [{"uuid": "$APP", "name": "one", "environment_id": 10, "build_pack": "dockerimage", "docker_registry_image_name": "traefik/whoami",
                      "docker_registry_image_tag": "v1.11", "ports_exposes": "3000", "fqdn": "https://one.test"}],
    "applications/$APP/envs": [{"key": "WHOAMI_PORT_NUMBER", "value": "3000"}, {"key": "WHOAMI_NAME", "value": "aethera"},
                               {"key": "DATABASE_URL", "value": "postgres://t1:secret@$DB:5432/app"}],
    "services": [{"uuid": "$STACK", "name": "two", "service_type": "hub", "environment_id": 10, "docker_compose_raw": COMPOSE}],
    "services/$STACK/envs": [], "services/$STACK/applications": [{"name": "client", "fqdn": "https://two.test"}, {"name": "api", "fqdn": "https://api.test"}],
}
class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        a = A.get(self.path.removeprefix("/api/v1/"))
        self.send_response(404 if a is None else 200); self.send_header("Content-Type", "application/json"); self.end_headers()
        self.wfile.write(json.dumps(a).encode())
    def log_message(self, *args): pass
HTTPServer(("0.0.0.0", 8000), Handler).serve_forever()
PY
D sh -c 'nohup python3 /tmp/coolify.py >/dev/null 2>&1 &'

# Visitors: 6 clients, half of them on kept connections. A kept connection that was closed while idle is opened again once, as browsers do.
docker exec -i "$DIND" sh -c 'cat > /tmp/load.py' <<'PY'
import collections, http.client, os, ssl, sys, threading, time
host, out = sys.argv[1], sys.argv[2]
ctx = ssl._create_unverified_context(); who = collections.Counter(); bad = []; resets = [0]; lock = threading.Lock(); last = [""]
class C(http.client.HTTPSConnection):
    def connect(self):
        import socket
        self.sock = ctx.wrap_socket(socket.create_connection(("127.0.0.1", 443), self.timeout), server_hostname=host)
def client(keep):
    c, used = None, False
    while not os.path.exists(out + ".stop"):
        for attempt in (0, 1):
            try:
                if c is None: c, used = C(host, timeout=15), False
                c.request("GET", "/"); r = c.getresponse(); body = r.read().decode()
                name = next((l[6:] for l in body.splitlines() if l.startswith("Name: ")), "?")
                with lock:
                    if r.status == 200: who[name] += 1; last[0] = name
                    else: bad.append(f"{time.strftime('%X')} {r.status}")
                used = True
                if not keep: c.close(); c = None
                break
            except Exception as e:
                c = None
                if used and attempt == 0: continue
                with lock:
                    if isinstance(e, (ConnectionError, ssl.SSLEOFError)): resets[0] += 1 # closed by Caddy itself: trouble behind it is a 502
                    else: bad.append(f"{time.strftime('%X')} {e!r}"[:90])
                break
        time.sleep(0.03)
ts = [threading.Thread(target=client, args=(i % 2 == 0,)) for i in range(6)]
[t.start() for t in ts]; [t.join() for t in ts]
open(out, "w").write(f"requests {sum(who.values())} failed {len(bad)} last {last[0]} resets {resets[0]} {dict(who)} {bad[:5]}\n")
PY
visitors() { # visitors start|stop <name> <host>
  if [ "$1" = start ]; then dsh "rm -f /tmp/load.$2 /tmp/load.$2.stop; nohup python3 /tmp/load.py $3 /tmp/load.$2 >/tmp/load.$2.err 2>&1 &"
  else dsh "touch /tmp/load.$2.stop"; wait_for "the visitors of $2 to finish" 30 "test -s /tmp/load.$2"; D cat "/tmp/load.$2"; fi
}
no_loss() { # no_loss <report> <last answered by>
  grep -Eq " failed 0 last $2 resets [0-3] " <<<"$1" || fail "expected no lost request and $2 at the end: $1"
}

# ---------------------------------------------------------------------------------------------------------------- 1. install and import
out="$(docker exec -e AETHERA_IMAGE=aethera-local/control-plane -e AETHERA_AGENT_IMAGE=aethera-local/agent -e AETHERA_UPDATER_IMAGE=aethera-local/updater \
  -e AETHERA_UPDATE_CHECK=false "$DIND" bash /deploy/install.sh --compose-file /deploy/docker-compose.prod.yml --dir /opt/aethera --version "$V" \
  --host 127.0.0.1 --admin-email "$EMAIL" 2>&1)" || { echo "$out"; fail "install.sh failed"; }
PASSWORD="$(sed -n 's/^ *Password: *\([^ ]*\).*/\1/p' <<<"$out")"
UI="$(dsh "sed -n 's/^AETHERA_HTTP_PORT=//p' /opt/aethera/.env")"
D curl -fsS -c /tmp/jar -o /dev/null -X POST -H 'Content-Type: application/json' -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}" "http://127.0.0.1:$UI/api/v1/auth/login"
api() { # api METHOD PATH [JSON]: body, then the status code on its own line
  local csrf; csrf="$(D curl -fsS -b /tmp/jar "http://127.0.0.1:$UI/api/v1/auth/csrf" | jq -r .token)"
  D curl -sS -w '\n%{http_code}\n' -X "$1" -b /tmp/jar -H "X-CSRF-Token: $csrf" -H 'Content-Type: application/json' ${3:+-d "$3"} "http://127.0.0.1:$UI/api/v1$2"
}
body() { sed '$d'; }
status() { tail -n1; }
follow() { # follow <path of the resource> <what> <succeeded state> : waits for a job or a deployment
  local state _
  for _ in $(seq 1 120); do
    state="$(api GET "$1" | body | jq -r .status)"
    case "$state" in "$3") return 0 ;; failed|cancelled) api GET "$1" | body | jq -c '{status, error, failedStep, failureReason}' >&2; fail "$2: $state" ;; succeeded) fail "$2: $state" ;; esac
    sleep 1
  done
  fail "$2 did not finish"
}
wait_for "Aethera's proxy" 90 'docker port aethera-traefik 80'
server="$(api GET /servers | body | jq -r '.items[] | select(.name=="local") | .id')"
gateway="$(dsh "docker network inspect bridge -f '{{(index .IPAM.Config 0).Gateway}}'")"
r="$(api POST /imports/coolify "{\"url\":\"http://$gateway:8000\",\"token\":\"t\",\"serverId\":\"$server\",\"applicationIds\":[\"$APP\"],\"serviceIds\":[\"$STACK\"]}")"
one="$(body <<<"$r" | jq -r '.results[] | select(.name=="one") | .applicationId // empty')"
two="$(body <<<"$r" | jq -r '.results[] | select(.name=="two") | .applicationId // empty')"
[ -n "$one" ] && [ -n "$two" ] || fail "the import did not create both: $r"
r="$(api POST "/applications/$one/handover/switch" '{}')"
[ "$(status <<<"$r")" = 409 ] && grep -q "Deploy the application" <<<"$r" || fail "a switch before the deployment was not refused: $r"
for app in "$one" "$two"; do
  follow "/deployments/$(api POST "/applications/$app/deployments" '{}' | body | jq -r .id)" "the deployment next to the running copy" running
done
[ -z "$(dsh "docker ps -q --filter label=aethera.workload=$two | xargs -n1 docker port")" ] || fail "the compose application published host ports"
ok "both run in Aethera next to their copies in Coolify"

# ---------------------------------------------------------------------------------------------------------------- 2. the database
container="$(dsh "docker ps -q --filter label=aethera.workload=$one")"
dsh "docker run --rm --network container:$container postgres:17 psql \"\$(docker exec $container /whoami --help >/dev/null 2>&1; docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' $container | sed -n 's/^DATABASE_URL=//p')\" -tAc 'select 6*7' | grep -qx 42" \
  || fail "the application here does not reach the database in Coolify with its own DATABASE_URL"
[ "$(dsh "docker inspect -f '{{.RestartCount}} {{.State.Running}}' $DB")" = "0 true" ] || fail "the database in Coolify was touched"
ok "the application here reaches the database in Coolify under the name it has there"

# ---------------------------------------------------------------------------------------------------------------- 3. switch and back
handover() { api GET "/applications/$1/handover" | body | jq -r "$2"; }
[ "$(handover "$two" '.state + " " + (.canSwitch|tostring)')" = "coolify true" ] || fail "the state before: $(api GET "/applications/$two/handover")"
visitors start one one.test; visitors start two two.test; visitors start api api.test
sleep 3
follow "/jobs/$(api POST "/applications/$one/handover/switch" '{}' | body | jq -r .id)" "the switch of one" succeeded
follow "/jobs/$(api POST "/applications/$two/handover/switch" '{}' | body | jq -r .id)" "the switch of two" succeeded
sleep 2
for n in one two api; do r="$(visitors stop "$n")"; no_loss "$r" aethera; info "$n: $r"; done
[ "$(handover "$one" .state) $(handover "$two" .state)" = "aethera aethera" ] || fail "the state after the switch"
for c in "$APP-124904" "client-$STACK" "api-$STACK"; do [ "$(dsh "docker inspect -f '{{.State.Running}}' $c")" = false ] || fail "$c still runs"; done
ok "both moved to Aethera without a failed request"

# 5. Coolify starts a copy again (a push does that): it stays out.
dsh "site $APP-999999 coolify coolify.applicationUuid=$APP one.test 3000 traefik/whoami:v1.11 --name coolify --port 3000"
visitors start one one.test; sleep 12
r="$(visitors stop one)"; no_loss "$r" aethera
# The proxy may ask the new copy for a moment, until its first check failed.
n="$(sed -n "s/.*'coolify': \([0-9]*\).*/\1/p" <<<"$r")"; [ "${n:-0}" -lt 60 ] || fail "a copy started by Coolify gets visitors: $r"
handover "$one" '.warnings[]' | grep "started its copy again" >/dev/null || fail "no warning about the copy that runs again"
D docker rm -f "$APP-999999" >/dev/null
ok "a copy that Coolify starts again stays without visitors ($r)"

visitors start one one.test; visitors start two two.test; visitors start api api.test
sleep 2
follow "/jobs/$(api POST "/applications/$one/handover/revert" '{}' | body | jq -r .id)" "the way back of one" succeeded
follow "/jobs/$(api POST "/applications/$two/handover/revert" '{}' | body | jq -r .id)" "the way back of two" succeeded
sleep 2
for n in one two api; do r="$(visitors stop "$n")"; no_loss "$r" coolify; info "$n: $r"; done
[ -z "$(D docker ps -aq --filter label=aethera.handover)" ] || fail "a bridge or a guard stayed behind"
ok "both went back to Coolify without a failed request"

# ---------------------------------------------------------------------------------------------------------------- 4. a site that fails
visitors start one one.test
D docker pause "$container" >/dev/null
follow "/jobs/$(api POST "/applications/$one/handover/switch" '{}' | body | jq -r .id)" "a switch to an application that hangs" failed
D docker unpause "$container" >/dev/null
r="$(visitors stop one)"; no_loss "$r" coolify
[ "$(handover "$one" .state)" = coolify ] || fail "a failed switch did not go back"
[ "$(dsh "docker inspect -f '{{.State.Running}}' $APP-124904")" = true ] || fail "a failed switch stopped the copy in Coolify"
wait_for "one.test after the failed switch" 10 "curl -fsSk -m 2 --resolve one.test:443:127.0.0.1 https://one.test/ | grep -q 'Name: coolify'"
ok "an application that hangs never gets a visitor ($r)"

echo "handover e2e: all checks passed"
