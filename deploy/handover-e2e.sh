#!/usr/bin/env bash
# End to end check of ADR 0019 to 0022 on a throw-away "host" (Docker-in-Docker): two applications move from Coolify to Aethera on the same server,
# one at a time, while visitors keep using them; then a database and an application with a volume move with their data;
# Aethera takes ports 80 and 443 over, and gives them back; at last everything has moved and Coolify is removed.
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
#   6. a PostgreSQL under constant writes, from a client in Coolify by its name and from outside by its port, moves with every row that was
#      acknowledged, under the same name and port, also for an application in another environment; a move that fails, and the way back, leave
#      Coolify's copy working on its own data
#   7. visitors of an application whose volume is copied wait and get an answer, none gets an error
#
#   8. Aethera's proxy takes ports 80 and 443 over with Coolify's certificates, and gives them back, while visitors from outside and from the
#      server itself keep coming: none is refused, and none sees another certificate
#
#   9. Coolify is removed while everything it had runs in Aethera: visitors and database clients notice nothing, also after a restart and new
#      deployments; nothing is deleted that was not asked for, and the last copy of a volume is archived before it goes
#
# E2E_PARTS="visitors data ports removal" (the default) runs parts 2 to 5, parts 6 and 7, part 8, and part 9; name one to run only that.
# E2E_ROUNDS=5 repeats part 8, to see rare losses.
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
NOTES=kya1exampleinflux0000001
PARTS="${E2E_PARTS:-visitors data ports removal}"
VISITORS="$DIND-visitors"

ok() { printf '[ ok ] %s\n' "$*"; }
info() { printf '[ .. ] %s\n' "$*"; }
D() { docker exec "$DIND" "$@"; }
dsh() { docker exec "$DIND" bash -c "$1"; }
jq() { docker exec -i "$DIND" jq "$@"; }
fail() {
  printf '[fail] %s\n' "$*" >&2
  { D docker ps -a --format '{{.Names}} {{.Image}} {{.Status}}'; dsh 'tail -n 12 /tmp/load.* 2>/dev/null'; for c in $(D docker ps -a --format '{{.Names}}' | grep -E '^aethera-(bridge|guard|agent)|^coolify-proxy|^db-|^writer'); do echo "---- $c"; D docker logs --tail 12 "$c"; done; } 2>&1 | cut -c1-280 >&2 || true
  exit 1
}
cleanup() { [ "${E2E_KEEP:-}" = 1 ] || docker rm -f -v "$DIND" "$VISITORS" >/dev/null 2>&1 || true; }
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
images=(postgres:17 redis:7 busybox:1.37 traefik/whoami:v1.11 "$TRAEFIK" "$CADDY" "aethera-local/control-plane:$V" "aethera-local/agent:$V" "aethera-local/updater:$V")
for image in "${images[@]}"; do docker image inspect "$image" >/dev/null 2>&1 || docker pull -q "$image" >/dev/null; done
docker rm -f -v "$DIND" "$VISITORS" >/dev/null 2>&1 || true
docker run -d --privileged --name "$DIND" -e DOCKER_TLS_CERTDIR= docker:27-dind >/dev/null
for _ in $(seq 1 60); do D docker info >/dev/null 2>&1 && break; sleep 1; done
D apk add --no-cache bash curl openssl coreutils jq python3 >/dev/null
docker save "${images[@]}" | docker exec -i "$DIND" docker load >/dev/null
docker cp "$WROOT/deploy" "$DIND:/deploy" >/dev/null

# ---------------------------------------------------------------------------------------------------------------- Coolify
# Certificates in Caddy's store as if Let's Encrypt had issued them: Caddy uses them and asks nobody, and so must Aethera's proxy.
dsh 'mkdir -p /ca && cd /ca && openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -keyout ca.key -out ca.crt -days 365 -subj "/CN=E2E CA" 2>/dev/null
for h in one two api notes; do d=/caddy/caddy/certificates/acme-v02.api.letsencrypt.org-directory/$h.test; mkdir -p $d
  openssl req -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -keyout $d/$h.test.key -out $h.csr -subj "/CN=$h.test" 2>/dev/null; echo "subjectAltName=DNS:$h.test" > ext
  openssl x509 -req -in $h.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 80 -extfile ext -out $d/$h.test.crt 2>/dev/null; cat ca.crt >> $d/$h.test.crt
  echo "{\"sans\":[\"$h.test\"],\"issuer_data\":{\"url\":\"https://acme-v02.api.letsencrypt.org/acme/cert/x\"}}" > $d/$h.test.json; done'
dsh "mkdir -p /dyn && printf 'import /dynamic/*.caddy\n' > /dyn/Caddyfile
docker network create coolify >/dev/null && docker network create $STACK >/dev/null
docker create --name coolify-proxy --network coolify -p 80:80 -p 443:443 -e CADDY_DOCKER_POLLING_INTERVAL=5s -e CADDY_DOCKER_CADDYFILE_PATH=/dynamic/Caddyfile \
  -p 443:443/udp -v /var/run/docker.sock:/var/run/docker.sock:ro -v /dyn:/dynamic -v /caddy:/data $CADDY >/dev/null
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
docker run -d --name $DB --network coolify -l coolify.managed=true -v postgres-data-$DB:/var/lib/postgresql/data -e POSTGRES_USER=t1 -e POSTGRES_PASSWORD=secret -e POSTGRES_DB=app postgres:17 >/dev/null
docker run -d --name $DB-proxy --network coolify -p 5433:5432 --entrypoint aethera-agent aethera-local/agent:$V bridge --target $DB --ports 5432 >/dev/null
docker run --rm -v ${NOTES}_files:/data busybox:1.37 sh -c 'echo Name: notes-of-coolify > /data/index.html; dd if=/dev/urandom of=/data/blob bs=1M count=60 2>/dev/null; chown -R 1000:1000 /data'
docker network create $NOTES >/dev/null; docker network connect $NOTES coolify-proxy
site web-$NOTES $NOTES coolify.serviceUuid=$NOTES notes.test 3000 --init -v ${NOTES}_files:/data busybox:1.37 httpd -f -p 3000 -h /data"
for s in one two api notes; do wait_for "$s.test" 40 "curl -fsSk -m 2 --resolve $s.test:443:127.0.0.1 https://$s.test/ | grep -Eq 'Name: (notes-of-)?coolify'"; done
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
NOTES = """services:
  web:
    image: busybox:1.37
    init: true
    command: ["httpd", "-f", "-p", "3000", "-h", "/data"]
    volumes: ["files:/data"]
volumes:
  files:
"""
A = {
    "projects": [{"id": 1, "uuid": "p1", "name": "Hub"}], "projects/p1/environments": [{"id": 10, "name": "production"}, {"id": 11, "name": "data"}],
    "databases": [{"uuid": "$DB", "name": "db", "database_type": "standalone-postgresql", "environment_id": 11, "image": "postgres:17", "postgres_user": "t1",
                   "postgres_password": "secret", "postgres_db": "app", "is_public": True, "public_port": 5433}],
    "databases/$DB/envs": [], "databases/$DB/storages": {"persistent_storages": [{"name": "postgres-data-$DB", "mount_path": "/var/lib/postgresql/data", "host_path": None}], "file_storages": []},
    "applications": [{"uuid": "$APP", "name": "one", "environment_id": 10, "build_pack": "dockerimage", "docker_registry_image_name": "traefik/whoami",
                      "docker_registry_image_tag": "v1.11", "ports_exposes": "3000", "fqdn": "https://one.test"}],
    "applications/$APP/envs": [{"key": "WHOAMI_PORT_NUMBER", "value": "3000"}, {"key": "WHOAMI_NAME", "value": "aethera"},
                               {"key": "DATABASE_URL", "value": "postgres://t1:secret@$DB:5432/app"}],
    "services": [{"uuid": "$STACK", "name": "two", "service_type": "hub", "environment_id": 10, "docker_compose_raw": COMPOSE},
                 {"uuid": "$NOTES", "name": "notes", "service_type": "notes", "environment_id": 10, "docker_compose_raw": NOTES}],
    "services/$NOTES/envs": [], "services/$NOTES/applications": [{"name": "web", "fqdn": "https://notes.test"}],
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
cat <<'PY' | docker exec -i "$DIND" sh -c 'cat > /tmp/load.py'
import collections, http.client, os, ssl, sys, threading, time
host, out, patience = sys.argv[1], sys.argv[2], 60 if sys.argv[1] == "notes.test" else 15
slowest = [0.0]
server = sys.argv[3] if len(sys.argv) > 3 else "127.0.0.1"; certificates = set()
ctx = ssl._create_unverified_context(); who = collections.Counter(); bad = []; resets = [0]; lock = threading.Lock(); last = [""]
class C(http.client.HTTPSConnection):
    def connect(self):
        import socket
        self.sock = ctx.wrap_socket(socket.create_connection((server, 443), self.timeout), server_hostname=host); certificates.add(self.sock.getpeercert(True))
def client(keep):
    c, used = None, False
    while not os.path.exists(out + ".stop"):
        for attempt in (0, 1):
            try:
                if c is None: c, used = C(host, timeout=patience), False
                t0 = time.time(); c.request("GET", "/"); r = c.getresponse(); body = r.read().decode()
                slowest[0] = max(slowest[0], time.time() - t0)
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
open(out, "w").write(f"requests {sum(who.values())} failed {len(bad)} last {last[0]} resets {resets[0]} slowest {slowest[0]:.1f}s certificates {len(certificates)} {dict(who)} {bad[:5]}\n")
PY
visitors() { # visitors start|stop <name> <host>
  if [ "$1" = start ]; then dsh "rm -f /tmp/load.$2 /tmp/load.$2.stop; nohup python3 /tmp/load.py $3 /tmp/load.$2 >/tmp/load.$2.err 2>&1 &"
  else dsh "touch /tmp/load.$2.stop"; wait_for "the visitors of $2 to finish" 70 "test -s /tmp/load.$2"; D cat "/tmp/load.$2"; fi
}
no_loss() { # no_loss <report> <last answered by>
  grep -Eq " failed 0 last $2 resets [0-3] " <<<"$1" || fail "expected no lost request and $2 at the end: $1"
}

# ---------------------------------------------------------------------------------------------------------------- 1. install and import
out="$(docker exec -e AETHERA_IMAGE=aethera-local/control-plane -e AETHERA_AGENT_IMAGE=aethera-local/agent -e AETHERA_UPDATER_IMAGE=aethera-local/updater \
  -e AETHERA_UPDATE_CHECK=false "$DIND" bash /deploy/install.sh --compose-file /deploy/docker-compose.prod.yml --dir /opt/aethera --version "$V" \
  --host 127.0.0.1 --admin-email "$EMAIL" --acme-email "$EMAIL" 2>&1)" || { echo "$out"; fail "install.sh failed"; }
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
r="$(api POST /imports/coolify "{\"url\":\"http://$gateway:8000\",\"token\":\"t\",\"serverId\":\"$server\",\"applicationIds\":[\"$APP\"],\"serviceIds\":[\"$STACK\",\"$NOTES\"],\"databaseIds\":[\"$DB\"]}")"
one="$(body <<<"$r" | jq -r '.results[] | select(.name=="one") | .applicationId // empty')"
two="$(body <<<"$r" | jq -r '.results[] | select(.name=="two") | .applicationId // empty')"
notes="$(body <<<"$r" | jq -r '.results[] | select(.name=="notes") | .applicationId // empty')"
db="$(body <<<"$r" | jq -r '.results[] | select(.name=="db") | .serviceId // empty')"
[ -n "$one" ] && [ -n "$two" ] && [ -n "$notes" ] && [ -n "$db" ] || fail "the import did not create all four: $r"
r="$(api POST "/applications/$one/handover/switch" '{}')"
[ "$(status <<<"$r")" = 409 ] && grep -q "Deploy the application" <<<"$r" || fail "a switch before the deployment was not refused: $r"
for app in "$one" "$two" "$notes"; do
  follow "/deployments/$(api POST "/applications/$app/deployments" '{}' | body | jq -r .id)" "the deployment next to the running copy" running
done
[ -z "$(dsh "docker ps -q --filter label=aethera.workload=$two | xargs -n1 docker port")" ] || fail "the compose application published host ports"
ok "both run in Aethera next to their copies in Coolify"

# ---------------------------------------------------------------------------------------------------------------- 2. the database
reaches_db() { # the application "one" here, with the DATABASE_URL it was imported with
  dsh "c=\$(docker ps -q --filter label=aethera.workload=$one); url=\$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' \$c | sed -n 's/^DATABASE_URL=//p')
    docker run --rm --network container:\$c postgres:17 psql \"\$url\" -tAc 'select 6*7' | grep -qx 42"
}
container="$(dsh "docker ps -q --filter label=aethera.workload=$one")"
handover() { api GET "/${3:-applications}/$1/handover" | body | jq -r "$2"; }
reaches_db || fail "the application here does not reach the database in Coolify with its own DATABASE_URL"
[ "$(dsh "docker inspect -f '{{.RestartCount}} {{.State.Running}}' $DB")" = "0 true" ] || fail "the database in Coolify was touched"
ok "the application here reaches the database in Coolify under the name it has there"

# ---------------------------------------------------------------------------------------------------------------- 3. switch and back
if [[ " $PARTS " == *" visitors "* ]]; then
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
fi

sql() { D docker exec "$1" psql -U t1 -d app -tAc "$2"; }
# Two clients that write all the time and note what was acknowledged: one is an application in Coolify, one connects from outside.
writer() { # writer <who> <docker network args> <host> <port>
  dsh "rm -f /tmp/acked.$1; touch /tmp/acked.$1; chmod 666 /tmp/acked.$1; docker rm -f writer-$1 >/dev/null 2>&1
  docker run -d --name writer-$1 --init $2 -e PGPASSWORD=secret -e PGCONNECT_TIMEOUT=2 -v /tmp/acked.$1:/acked postgres:17 bash -c \
    'n=0; while :; do n=\$((n+1)); psql -h $3 -p $4 -U t1 -d app -qc \"insert into live values (\\\$\\\$$1\\\$\\\$, \$n)\" 2>/dev/null && echo \$n >> /acked; sleep 0.05; done' >/dev/null"
}
acked() { dsh "wc -l < /tmp/acked.$1"; }
here() { dsh "docker ps -q --filter label=aethera.workload=$db"; }

if [[ " $PARTS " == *" data "* ]]; then
# ---------------------------------------------------------------------------------------------------------------- 6. a database with its data
sql "$DB" "create table old as select g id, md5(g::text) v from generate_series(1, 200000) g; create table live(who text, n int, primary key (who, n))" >/dev/null
writer coolify "--network coolify" "$DB" 5432
writer laptop "--network host" 127.0.0.1 5433
writes_on() { # both writers get through now
  local a b; a="$(acked coolify)"; b="$(acked laptop)"
  wait_for "$1: the application in Coolify to write again" 30 "[ \$(wc -l < /tmp/acked.coolify) -gt $((a + 5)) ]"
  wait_for "$1: the client outside to write again" 30 "[ \$(wc -l < /tmp/acked.laptop) -gt $((b + 5)) ]"
}
all_rows() { # all_rows <container>: everything that was acknowledged is there
  local who
  for who in coolify laptop; do
    dsh "cp /tmp/acked.$who /tmp/check.$who; docker exec -i $1 psql -U t1 -d app -tAc \"select n from live where who = '$who'\" | sort > /tmp/rows.$who; sort /tmp/check.$who | comm -23 - /tmp/rows.$who | wc -l | grep -qx 0" \
      || fail "$2: rows that were acknowledged to $who are missing"
  done
  [ "$(sql "$1" "select count(*) || ' ' || md5(string_agg(v, '' order by id)) from old")" = "$OLD_SUM" ] || fail "$2: the old rows differ"
}
OLD_SUM="$(sql "$DB" "select count(*) || ' ' || md5(string_agg(v, '' order by id)) from old")"
writes_on "before the move"
[ "$(handover "$db" '.state + " " + (.canSwitch|tostring) + " " + (.ports|tostring)' services)" = "coolify true [5433]" ] || fail "the database before: $(api GET "/services/$db/handover")"

[ "$(handover "$db" '.volumes[0].sizeBytes // 0' services)" -gt 20000000 ] || fail "the size of the data is not known: $(api GET "/services/$db/handover")"

# A move that cannot work: the image is not a PostgreSQL.
r="$(api PATCH "/services/$db" '{"image":"busybox:1.37"}')"; [ "$(status <<<"$r")" = 200 ] || fail "the image was not changed: $r"
follow "/jobs/$(api POST "/services/$db/handover/switch" '{}' | body | jq -r .id)" "a move to an image that does not start" failed
writes_on "after the move that failed"
all_rows "$DB" "after the move that failed"
[ "$(handover "$db" .state services)" = coolify ] || fail "a failed move did not go back: $(api GET "/services/$db/handover")"
api PATCH "/services/$db" '{"image":"postgres:17"}' >/dev/null
ok "a move that fails gives the database back to Coolify"

t0="$(acked coolify)"
follow "/jobs/$(api POST "/services/$db/handover/switch" '{}' | body | jq -r .id)" "the move of the database" succeeded
writes_on "after the move"
all_rows "$(here)" "after the move"
# The archive is a backup that can be opened, with the tool every backup is opened with.
dsh "f=\$(ls /var/lib/aethera/backups/coolify/db-*/*Z-postgres-data-$DB.tar.gz.aeb | tail -1); aethera backup-decrypt \$f /tmp/db.tar.gz >/dev/null && tar tzf /tmp/db.tar.gz | grep -qx ./PG_VERSION" \
  || fail "the archive of the data cannot be opened"
[ "$(dsh "docker inspect -f '{{.State.Running}}' $DB $DB-proxy" | tr '\n' ' ')" = "false false " ] || fail "Coolify's database still runs"
dsh "docker port $(here) 5432 | grep -q ':5433'" || fail "port 5433 does not lead to the database here"
[ "$(D docker network ls -q --filter name=aethera-env- | wc -l)" -ge 2 ] || fail "the environments share one network: nothing here is about two"
reaches_db || fail "the application in another environment lost the database"
ok "the database moved with every acknowledged row, its name and its port ($t0 to $(acked coolify) writes by name)"

# New containers on either side find each other again.
follow "/deployments/$(api POST "/services/$db/deployments" '{}' | body | jq -r .id)" "a new deployment of the database" running
writes_on "after a new deployment of the database"
reaches_db || fail "the application lost the database when that was deployed again"
follow "/deployments/$(api POST "/applications/$one/deployments" '{}' | body | jq -r .id)" "a new deployment of the application" running
reaches_db || fail "the application lost the database when it was deployed again itself"
all_rows "$(here)" "after the new deployments"
ok "the name and the port stay through new deployments of both"

# The rows of the time in Aethera stay in Aethera: start counting anew for Coolify's copy.
D docker rm -f writer-coolify writer-laptop >/dev/null
follow "/jobs/$(api POST "/services/$db/handover/revert" '{}' | body | jq -r .id)" "the way back of the database" succeeded
[ "$(sql "$DB" "select count(*) || ' ' || md5(string_agg(v, '' order by id)) from old")" = "$OLD_SUM" ] || fail "Coolify's own data changed"
sql "$DB" "truncate live" >/dev/null
writer coolify "--network coolify" "$DB" 5432; writer laptop "--network host" 127.0.0.1 5433
writes_on "after the way back"
all_rows "$DB" "after the way back"
reaches_db || fail "the application lost the database on the way back"
[ -z "$(here)" ] || fail "the database here still runs after the way back"
D docker rm -f writer-coolify writer-laptop >/dev/null
ok "the way back starts Coolify's database on its own data"

# ---------------------------------------------------------------------------------------------------------------- 7. an application with a volume
sum() { dsh "docker run --rm -v $1:/d busybox:1.37 sh -c 'cd /d && find . -type f -exec md5sum {} + | sort; stat -c \"%u %g %n\" blob'"; }
[ "$(handover "$notes" '.volumes[0].path')" = /data ] || fail "the volume was not found: $(api GET "/applications/$notes/handover")"
visitors start notes notes.test
follow "/jobs/$(api POST "/applications/$notes/handover/switch" '{}' | body | jq -r .id)" "the switch of notes" succeeded
r="$(visitors stop notes)"; no_loss "$r" notes-of-coolify
volume="$(dsh "docker inspect -f '{{range .Mounts}}{{.Name}}{{end}}' \$(docker ps -q --filter label=aethera.workload=$notes)")"
[ "$volume" != "${NOTES}_files" ] && [ "$(sum "$volume")" = "$(sum "${NOTES}_files")" ] || fail "the volume here differs from Coolify's"
[ "$(dsh "docker inspect -f '{{.State.Running}}' web-$NOTES")" = false ] || fail "Coolify's copy still runs"
info "notes: $r"
ok "visitors waited for the application with its volume, and none got an error"
visitors start notes notes.test
follow "/jobs/$(api POST "/applications/$notes/handover/revert" '{}' | body | jq -r .id)" "the way back of notes" succeeded
r="$(visitors stop notes)"; no_loss "$r" notes-of-coolify
[ -z "$(D docker ps -aq --filter label=aethera.handover)" ] || fail "a bridge or a guard stayed behind"
ok "the way back of the application ($r)"
fi

if [[ " $PARTS " == *" ports "* ]]; then
# ---------------------------------------------------------------------------------------------------------------- 8. ports 80 and 443
docker run -d --name "$VISITORS" docker:27-dind sleep 3600 >/dev/null
docker exec "$VISITORS" apk add --no-cache python3 >/dev/null
D cat /tmp/load.py | docker exec -i "$VISITORS" sh -c 'cat > /tmp/load.py'
ADDRESS="$(docker inspect -f '{{.NetworkSettings.Networks.bridge.IPAddress}}' "$DIND")"
from_outside() { # from_outside start|stop <name>
  if [ "$1" = start ]; then docker exec "$VISITORS" sh -c "rm -f /tmp/load.$2 /tmp/load.$2.stop; nohup python3 /tmp/load.py $2.test /tmp/load.$2 $ADDRESS >/tmp/load.$2.err 2>&1 &"
  else docker exec "$VISITORS" sh -c "touch /tmp/load.$2.stop; for i in \$(seq 1 70); do [ -s /tmp/load.$2 ] && break; sleep 1; done; cat /tmp/load.$2"; fi
}
takeover() { api GET "/servers/$server/proxy/takeover" | body | jq -r "$1"; }
readiness='[.sites[] | .host + "=" + .readiness] | sort | join(" ")'
serial() { dsh "echo | openssl s_client -connect 127.0.0.1:443 -servername $1 2>/dev/null | openssl x509 -noout -serial"; }

for app in "$one" "$two"; do follow "/jobs/$(api POST "/applications/$app/handover/switch" '{}' | body | jq -r .id)" "a switch before the takeover" succeeded; done
[ "$(takeover '.holder + " " + (.blockers | length | tostring)')" = "coolify 0" ] || fail "the takeover before: $(api GET "/servers/$server/proxy/takeover")"
[ "$(takeover "$readiness")" = "api.test=prepare notes.test=coolify one.test=prepare two.test=prepare" ] || fail "the sites before: $(takeover "$readiness")"
r="$(api POST "/servers/$server/proxy/takeover" '{}')"; [ "$(status <<<"$r")" = 409 ] || fail "sites that would stop did not need a yes: $r"

# Its automatic address has no certificate yet: Aethera would rightly ask the real Let's Encrypt for one after the takeover.
for d in $(api GET "/domains?workloadId=$one" | body | jq -r '.items[] | select(.hostname | endswith("sslip.io")) | .id'); do api DELETE "/domains/$d" >/dev/null; done
for s in one two api; do from_outside start $s; done
sleep 2
r="$(api POST "/servers/$server/proxy/takeover/prepare" '{}' | body)"
[ "$(jq -r '(.domains | sort | join(" ")) + " " + (.problems | length | tostring)' <<<"$r")" = "api.test one.test two.test 0" ] || fail "preparing: $r"
for d in $(jq -r '.deployments[].deploymentId' <<<"$r"); do follow "/deployments/$d" "a deployment with the address" running; done
[ "$(takeover "$readiness")" = "api.test=ready notes.test=coolify one.test=ready two.test=ready" ] || fail "the sites after preparing: $(takeover "$readiness")"
for s in one two api; do r="$(from_outside stop $s)"; no_loss "$r" aethera; info "$s: $r"; done
ok "the applications have their addresses here, and no visitor noticed the deployments"

before="$(serial one.test) $(serial two.test)"
for round in $(seq 1 "${E2E_ROUNDS:-1}"); do
[ "$round" = 1 ] || info "round $round"
for s in one two api; do from_outside start $s; done; visitors start one one.test
sleep 2
follow "/jobs/$(api POST "/servers/$server/proxy/takeover" '{"leaveSites":true}' | body | jq -r .id)" "the takeover" succeeded
sleep 2
for s in one two api; do r="$(from_outside stop $s)"; no_loss "$r" aethera; grep -q " resets 0 .* certificates 1 " <<<"$r" || fail "connections were cut, or visitors saw another certificate: $r"; info "$s: $r"; done
r="$(visitors stop one)"; no_loss "$r" aethera; info "one, from the server itself: $r"
[ "$(serial one.test) $(serial two.test)" = "$before" ] || fail "the certificates changed: $before -> $(serial one.test) $(serial two.test)"
[ "$(takeover .holder) $(dsh "docker inspect -f '{{.State.Running}}' coolify-proxy")" = "aethera false" ] || fail "who has the ports: $(takeover .holder)"
dsh "docker port aethera-traefik 443 | grep -q ':443' && [ -z \"\$(docker ps -aq --filter name=interim)\" ]" || fail "the proxies after the takeover: $(D docker ps -a)"
[ -z "$(D docker logs aethera-traefik 2>&1 | grep -i 'unable to obtain')" ] || fail "Aethera's proxy asked for a certificate: $(D docker logs aethera-traefik 2>&1 | grep -i 'unable to obtain')"
[ "$(status <<<"$(api POST "/applications/$one/handover/revert" '{}')")" = 409 ] || fail "an application went back to a proxy without ports"
ok "Aethera has ports 80 and 443 with the same certificates, and no visitor was refused"

for s in one two api; do from_outside start $s; done
sleep 2
follow "/jobs/$(api POST "/servers/$server/proxy/takeover/revert" '{}' | body | jq -r .id)" "giving the ports back" succeeded
sleep 2
for s in one two api; do r="$(from_outside stop $s)"; no_loss "$r" aethera; info "$s: $r"; done
[ "$(takeover .holder) $(serial one.test) $(serial two.test)" = "coolify $before" ] || fail "after giving the ports back: $(takeover .holder)"
wait_for "the site that never moved" 20 "curl -fsSk -m 2 --resolve notes.test:443:127.0.0.1 https://notes.test/ | grep -q notes-of-coolify"
ok "Coolify's proxy has the ports again, and no visitor was refused"
done
fi

if [[ " $PARTS " == *" removal "* ]]; then
# ---------------------------------------------------------------------------------------------------------------- 9. without Coolify
# What an installation of Coolify has besides: itself with its database, an application nobody imported, and things of the owner next to it.
dsh "docker run -d --name coolify --network coolify traefik/whoami:v1.11 >/dev/null
docker run -d --name coolify-db --network coolify -v coolify-db:/var/lib/postgresql/data -e POSTGRES_PASSWORD=x postgres:17 >/dev/null
docker run -d --name shop1exampleapplication1-1 --network coolify -l coolify.managed=true -l coolify.resourceName=shop -v shop-data:/data busybox:1.37 sh -c 'echo order > /data/orders; sleep 9999' >/dev/null
docker run -d --name mine -v precious:/data busybox:1.37 sh -c 'echo mine > /data/file; sleep 9999' >/dev/null"
coolify() { api GET "/servers/$server/coolify" | body | jq -r "$1"; }
confirm="?confirm=local"

r="$(api POST "/servers/$server/coolify/remove$confirm" '{}')"; [ "$(status <<<"$r")" = 409 ] || fail "Coolify could be removed while its proxy serves: $r"
for app in "$one" "$two" "$notes"; do
  [ "$(handover "$app" .state)" = aethera ] || follow "/jobs/$(api POST "/applications/$app/handover/switch" '{}' | body | jq -r .id)" "a switch before the removal" succeeded
done
[ "$(sql "$DB" "select to_regclass('live') is null")" = f ] || sql "$DB" "create table live(who text, n int, primary key (who, n))" >/dev/null
sql "$DB" "truncate live" >/dev/null
follow "/jobs/$(api POST "/services/$db/handover/switch" '{}' | body | jq -r .id)" "the move of the database before the removal" succeeded
for d in $(api GET "/domains?workloadId=$one" | body | jq -r '.items[] | select(.hostname | endswith("sslip.io")) | .id'); do api DELETE "/domains/$d" >/dev/null; done
for d in $(api POST "/servers/$server/proxy/takeover/prepare" '{}' | body | jq -r '.deployments[].deploymentId'); do follow "/deployments/$d" "a deployment with the address" running; done
follow "/jobs/$(api POST "/servers/$server/proxy/takeover" '{}' | body | jq -r .id)" "the takeover before the removal" succeeded

[ "$(coolify '[.resources[] | .name + "=" + .state] | sort | join(" ")')" = "db=moved notes=moved one=moved shop=active two=moved" ] || fail "what Coolify has: $(api GET "/servers/$server/coolify")"
r="$(api POST "/servers/$server/coolify/remove$confirm" '{}')"; [ "$(status <<<"$r")" = 409 ] && grep -q shop <<<"$r" || fail "an application that is only in Coolify was not mentioned: $r"
[ "$(status <<<"$(api POST "/servers/$server/coolify/remove" '{"discard":["shop1exampleapplication1"]}')")" = 428 ] || fail "no confirmation was needed"
ok "what would be lost with Coolify is named, and nothing goes without it"

volumes="$(D docker volume ls -q | sort)"
writer laptop "--network host" 127.0.0.1 5433
for s in one two api notes; do visitors start $s $s.test; done
sleep 2
follow "/jobs/$(api POST "/servers/$server/coolify/remove$confirm" '{"discard":["shop1exampleapplication1"]}' | body | jq -r .id)" "removing Coolify" succeeded
sleep 2
for s in one two api; do r="$(visitors stop $s)"; no_loss "$r" aethera; grep -q " resets 0 " <<<"$r" || fail "connections were cut: $r"; done
r="$(visitors stop notes)"; no_loss "$r" notes-of-coolify
[ -z "$(D docker ps -a --format '{{.Names}}' | grep -E '^coolify|shop1example|^aethera-(bridge|guard)' || true)" ] && [ -z "$(dsh "docker ps -aq --filter label=coolify.managed")" ] || fail "containers of Coolify are left: $(D docker ps -a --format '{{.Names}}')"
[ -z "$(D docker network ls -q --filter name=coolify)" ] || fail "the network of Coolify is left"
gone="$(comm -23 <(echo "$volumes") <(D docker volume ls -q | sort))"; [ -z "$gone" ] || fail "volumes were deleted with the containers: $gone"
[ "$(dsh "docker inspect -f '{{.State.Running}}' mine")" = true ] || fail "a container of the owner was touched"
ok "Coolify is gone, no visitor noticed, and every volume is still there"

# Everything has to stand on its own now: containers that start again, and new ones, must not need anything of Coolify.
dsh "docker restart \$(docker ps -q --filter label=aethera.managed --filter label=aethera.workload) aethera-traefik >/dev/null"
for s in one two api notes; do wait_for "$s.test after a restart" 60 "curl -fsSk -m 3 --resolve $s.test:443:127.0.0.1 https://$s.test/ | grep -Eq 'Name: (aethera|notes-of-coolify)'"; done
follow "/deployments/$(api POST "/services/$db/deployments" '{}' | body | jq -r .id)" "a deployment of the database without Coolify" running
follow "/deployments/$(api POST "/applications/$one/deployments" '{}' | body | jq -r .id)" "a deployment of an application without Coolify" running
reaches_db || fail "the application does not reach the database by its former name any more"
a="$(acked laptop)"; wait_for "the client outside to write again" 40 "[ \$(wc -l < /tmp/acked.laptop) -gt $((a + 5)) ]"
D docker rm -f writer-laptop >/dev/null
[ "$(sql "$(here)" "select count(*) from live where who = 'laptop'")" -ge "$(acked laptop)" ] || fail "rows that were acknowledged are missing"
[ "$(status <<<"$(api POST "/applications/$one/handover/revert" '{}')")" = 409 ] || fail "an application could go back to a copy that is gone"
ok "a restart and new deployments work without Coolify, and the database keeps its name and port"

[ "$(coolify '.presence + " " + ([.volumes[] | .name + "=" + (.copied | tostring)] | sort | join(" "))')" = "leftovers coolify-db=false ${NOTES}_files=true postgres-data-$DB=true shop-data=false" ] || fail "what is left: $(api GET "/servers/$server/coolify")"
r="$(api POST "/servers/$server/coolify/volumes/remove$confirm" '{"volumes":["precious"]}')"; [ "$(status <<<"$r")" = 422 ] || fail "a volume of the owner could be deleted: $r"
[ "$(status <<<"$(api POST "/servers/$server/coolify/archives/remove$confirm" '{}')")" = 409 ] || fail "the archives could go before the volumes"
follow "/jobs/$(api POST "/servers/$server/coolify/volumes/remove$confirm" "{\"volumes\":[\"coolify-db\",\"shop-data\",\"${NOTES}_files\",\"postgres-data-$DB\"]}" | body | jq -r .id)" "deleting the volumes" succeeded
[ -z "$(D docker volume ls -q | grep -E "^coolify-db$|^shop-data$|^${NOTES}_files$|^postgres-data-" || true)" ] && dsh "docker volume inspect precious >/dev/null" || fail "the volumes after deleting: $(D docker volume ls -q)"
dsh "f=\$(ls /var/lib/aethera/backups/coolify/removed/*-shop-data.tar.gz.aeb); aethera backup-decrypt \$f /tmp/shop.tar.gz >/dev/null && tar xzOf /tmp/shop.tar.gz ./orders | grep -qx order" || fail "the last copy of a volume was not archived before it went"
ok "the volumes are deleted, and the last copy of what was only in Coolify is in an archive"

follow "/jobs/$(api POST "/servers/$server/coolify/archives/remove$confirm" '{}' | body | jq -r .id)" "deleting the archives" succeeded
[ -z "$(dsh "find /var/lib/aethera/backups/coolify -type f")" ] && [ "$(coolify .presence)" = none ] || fail "archives are left: $(dsh "find /var/lib/aethera/backups/coolify -type f")"
for s in one two api notes; do dsh "curl -fsSk -m 3 --resolve $s.test:443:127.0.0.1 https://$s.test/ >/dev/null" || fail "$s.test does not work at the end"; done
ok "nothing of Coolify is left, and every site works"
fi

echo "handover e2e: all checks passed"
