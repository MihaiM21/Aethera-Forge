#!/usr/bin/env bash
# End to end check of ADR 0017 on a throw-away "host" (Docker-in-Docker): Aethera is installed next to another platform that already
# holds ports 80, 443 and 8080, the way Coolify does, and takes 80 and 443 over at the end.
#
#   bash deploy/coexistence-e2e.sh
#
# What it proves:
#   1. install.sh finds the taken ports by itself: another UI port, Aethera's proxy on 18080/18443; the other site never stops answering
#   2. a port that is asked for but taken is refused before anything is installed
#   3. an application deployed in Aethera answers through Aethera's proxy, and neither proxy serves the other's sites
#      also: a database and a one-click service imported from a stand-in for Coolify's API deploy, and answer to the host names and the
#      password that the applications of that platform use (ADR 0018)
#      also: Aethera's scheduled cleanup removes its own old images, and leaves the other platform's images and the build cache alone
#   4. taking 80 and 443 over is refused while they are held (naming the container), and changes nothing
#   5. PUT /system/http-port moves the UI through the updater; a taken port is refused and the UI stays
#   6. once the other proxy is stopped, Aethera's takes 80 and 443 over, and the application answers there without a redeploy
#
# Needs Docker. Builds the images from this checkout unless E2E_SKIP_BUILD=1. E2E_KEEP=1 leaves the host container running.
set -euo pipefail
export MSYS_NO_PATHCONV=1

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
WROOT="$(cd "$ROOT" && { pwd -W 2>/dev/null || pwd; })"
V="${E2E_VERSION:-0.9.0}"
DIND="aethera-coexistence-e2e"
EMAIL="owner@e2e.test"

ok() { printf '[ ok ] %s\n' "$*"; }
info() { printf '[ .. ] %s\n' "$*"; }
D() { docker exec "$DIND" "$@"; }
dsh() { docker exec "$DIND" bash -c "$1"; }
jq() { docker exec -i "$DIND" jq "$@"; }
fail() {
  printf '[fail] %s\n' "$*" >&2
  { D docker ps -a; for c in aethera-aethera-1 aethera-agent-1 aethera-updater-1 aethera-traefik; do echo "---- $c"; D docker logs --tail 25 "$c"; done; dsh 'cat /tmp/watch'; } 2>&1 | cut -c1-300 >&2 || true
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
images=(postgres:17 redis:7 traefik/whoami:v1.11 alpine:3.18 busybox:1.36 "$TRAEFIK" "aethera-local/control-plane:$V" "aethera-local/agent:$V" "aethera-local/updater:$V")
for image in "${images[@]}"; do docker image inspect "$image" >/dev/null 2>&1 || docker pull -q "$image" >/dev/null; done
docker rm -f -v "$DIND" >/dev/null 2>&1 || true
docker run -d --privileged --name "$DIND" -e DOCKER_TLS_CERTDIR= docker:27-dind >/dev/null
for _ in $(seq 1 60); do D docker info >/dev/null 2>&1 && break; sleep 1; done
D apk add --no-cache bash curl openssl coreutils jq python3 >/dev/null
docker save "${images[@]}" | docker exec -i "$DIND" docker load >/dev/null
docker cp "$WROOT/deploy" "$DIND:/deploy" >/dev/null
ok "a fresh Linux host with Docker is ready"

# ---------------------------------------------------------------------------------------------------------------- the other platform
# Coolify's proxy as it runs on a server: Traefik with the entry points `http` and `https`, ports 80, 443 and 8080, routes from labels.
dsh "docker network create coolify >/dev/null
docker run -d --name coolify-proxy --network coolify -p 80:80 -p 443:443 -p 8080:8080 -v /var/run/docker.sock:/var/run/docker.sock:ro $TRAEFIK \
  --entrypoints.http.address=:80 --entrypoints.https.address=:443 --api.insecure=true --providers.docker=true --providers.docker.exposedbydefault=false >/dev/null
docker run -d --name coolify-site --network coolify -l traefik.enable=true -l 'traefik.http.routers.old.rule=Host(\`old.test\`)' \
  -l traefik.http.routers.old.entryPoints=http -l traefik.http.services.old.loadbalancer.server.port=80 traefik/whoami:v1.11 --name old-site >/dev/null"
wait_for "the other platform's site" 30 'curl -fsS -m 2 -H "Host: old.test" http://127.0.0.1/ | grep -q old-site'
# A visitor of that site for the whole test: one request every 200 ms, one line per failure.
docker exec -d "$DIND" bash -c ': > /tmp/watch; echo 0 > /tmp/watch-count; n=0; while [ ! -e /tmp/watch-stop ]; do curl -fsS -m 3 -o /dev/null -H "Host: old.test" http://127.0.0.1/ 2>>/tmp/watch || echo "failed $(date -u +%T)" >> /tmp/watch; n=$((n+1)); echo $n > /tmp/watch-count; sleep 0.2; done'
# Images that no container uses and that are older than the cleanup's limit: one the other platform keeps for its rollback, one of an
# earlier Aethera. And a build of the other platform, for the cache.
dsh "docker tag alpine:3.18 a0exampleapplication0001_api:0123abcd && docker tag busybox:1.36 aethera-local/agent:0.0.1 && docker rmi alpine:3.18 busybox:1.36 >/dev/null
printf 'FROM a0exampleapplication0001_api:0123abcd\nRUN echo built > /built\n' | docker build -q -t a0exampleapplication0001_api:new - >/dev/null"
build_cache() { dsh "docker system df --format '{{.Type}}={{.TotalCount}}' | sed -n 's/^Build Cache=//p'"; }
cache_before="$(build_cache)"
[ "$cache_before" -gt 0 ] || fail "the other platform's build left no cache to check"
ok "another platform holds 80, 443 and 8080 and serves old.test"

# ---------------------------------------------------------------------------------------------------------------- 1, 2. install
install() {
  docker exec -e AETHERA_IMAGE=aethera-local/control-plane -e AETHERA_AGENT_IMAGE=aethera-local/agent -e AETHERA_UPDATER_IMAGE=aethera-local/updater \
    -e AETHERA_UPDATE_CHECK=false -e AETHERA_HEALTH_TIMEOUT=60 "$DIND" bash /deploy/install.sh \
    --compose-file /deploy/docker-compose.prod.yml --dir /opt/aethera --version "$V" --host 127.0.0.1 --admin-email "$EMAIL" "$@" 2>&1 # no --acme-email: the proxy would contact the real Let's Encrypt
}
if out="$(install --http-port 8080)"; then fail "install.sh accepted a taken port"; fi
grep -q "port 8080 is already used" <<<"$out" || { echo "$out"; fail "install.sh did not say that port 8080 is taken"; }
[ -z "$(D docker ps -aq --filter name=aethera-)" ] || fail "a refused installation left containers behind"
dsh 'rm -rf /opt/aethera'
ok "a port that was asked for and is taken is refused before anything starts"

out="$(install)" || { echo "$out"; fail "install.sh failed next to the other platform"; }
sed 's/^/       /' <<<"$out" | tail -14
PASSWORD="$(sed -n 's/^ *Password: *\([^ ]*\).*/\1/p' <<<"$out")"
UI="$(dsh "sed -n 's/^AETHERA_HTTP_PORT=//p' /opt/aethera/.env")"
[ "$UI" = 8090 ] || fail "the UI port is '$UI', expected 8090"
wait_for "Aethera's proxy on 18080" 90 'docker port aethera-traefik 80 | grep -q ":18080$" && docker port aethera-traefik 443 | grep -q ":18443$"'
ok "installed without any port option: UI on $UI, proxy on 18080 and 18443"

# ---------------------------------------------------------------------------------------------------------------- API helpers
api() { # api METHOD PATH [JSON]: body, then the status code on its own line
  local csrf; csrf="$(D curl -fsS -b /tmp/jar "http://127.0.0.1:$UI/api/v1/auth/csrf" | jq -r .token)"
  D curl -sS -w '\n%{http_code}\n' -X "$1" -b /tmp/jar -H "X-CSRF-Token: $csrf" -H 'Content-Type: application/json' ${3:+-d "$3"} "http://127.0.0.1:$UI/api/v1$2"
}
body() { sed '$d'; }
status() { tail -n1; }
login() { D curl -fsS -c /tmp/jar -o /dev/null -X POST -H 'Content-Type: application/json' -d "{\"email\":\"$EMAIL\",\"password\":\"$PASSWORD\"}" "http://127.0.0.1:$UI/api/v1/auth/login" || fail "cannot sign in on port $UI"; }
login

# ---------------------------------------------------------------------------------------------------------------- 3. an application
server="$(api GET /servers | body | jq -r '.items[] | select(.name=="local") | .id')"
project="$(api POST /projects '{"name":"Move"}' | body | jq -r .id)"
environment="$(api GET "/projects/$project/environments" | body | jq -r '(.items // .)[0].id // empty')"
[ -n "$environment" ] || environment="$(api POST "/projects/$project/environments" '{"name":"production"}' | body | jq -r .id)"
app="$(api POST /applications "{\"name\":\"new-site\",\"environmentId\":\"$environment\",\"serverId\":\"$server\",\"sourceKind\":\"dockerImage\",\"image\":{\"image\":\"traefik/whoami\",\"tag\":\"v1.11\"},\"runtime\":{\"ports\":[{\"containerPort\":80,\"isHttp\":true}]}}" | body)"
app_id="$(jq -r '.id // empty' <<<"$app")"
[ -n "$app_id" ] || fail "the application was not created: $app"
r="$(api POST "/applications/$app_id/domains" '{"hostname":"new.test","httpsEnabled":false}')"
[ "$(status <<<"$r")" = 201 ] || fail "the domain was not added: $r"
deployment="$(api POST "/applications/$app_id/deployments" '{}' | body | jq -r .id)"
for _ in $(seq 1 90); do
  state="$(api GET "/deployments/$deployment" | body | jq -r .status)"
  case "$state" in running) break ;; failed|cancelled) api GET "/deployments/$deployment" | body | jq -c '{status, failedStep, failureMessage}' >&2; fail "the deployment is $state" ;; esac
  sleep 1
done
wait_for "new.test on Aethera's proxy" 20 'curl -fsS -m 2 -H "Host: new.test" http://127.0.0.1:18080/ | grep -q "Host: new.test"'
[ "$(dsh 'curl -s -o /dev/null -w "%{http_code}" -H "Host: new.test" http://127.0.0.1/')" = 404 ] || fail "the other proxy serves Aethera's site"
[ "$(dsh 'curl -s -o /dev/null -w "%{http_code}" -H "Host: old.test" http://127.0.0.1:18080/')" = 404 ] || fail "Aethera's proxy serves the other platform's site"
ok "an application answers through Aethera's proxy, and neither proxy serves the other's sites"
container="$(dsh "docker ps -q --filter label=aethera.workload=$app_id")"

# ---------------------------------------------------------------------------------------------------------------- 3b. the import
# Coolify's API as 4.7.13 answers a token with read:sensitive, for one database and one service.
docker exec -i "$DIND" sh -c 'cat > /tmp/coolify.py' <<'PY'
import json
from http.server import BaseHTTPRequestHandler, HTTPServer
COMPOSE = """services:
  web:
    image: traefik/whoami:v1.11
    container_name: web
    exclude_from_hc: true
    command: ["--name", "from-coolify"]
    environment:
      - SERVICE_URL_WEB_80
      - TITLE=${SERVICE_PASSWORD_WEB}
    volumes:
      - web-data:/data
    ports:
      - "80:80"
    labels:
      - traefik.enable=true
"""
ANSWERS = {
    "projects": [{"id": 1, "uuid": "p1", "name": "Old"}],
    "projects/p1/environments": [{"id": 10, "name": "production"}],
    "applications": [],
    "databases": [{"uuid": "pgformername", "name": "main-db", "database_type": "standalone-postgresql", "environment_id": 10, "image": "postgres:17",
                   "postgres_user": "t1", "postgres_password": "p@ss-word", "postgres_db": "turnone", "is_public": True, "public_port": 5432}],
    "databases/pgformername/envs": [],
    "databases/pgformername/storages": {"persistent_storages": [{"name": "postgres-data-x", "mount_path": "/var/lib/postgresql/data"}], "file_storages": []},
    "services": [{"uuid": "svcformername", "name": "tool", "service_type": "tool", "environment_id": 10, "docker_compose_raw": COMPOSE}],
    "services/svcformername/envs": [{"key": "SERVICE_PASSWORD_WEB", "value": "s3cret"}],
    "services/svcformername/applications": [{"name": "web", "fqdn": "http://tool.test"}],
}
class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        ok = self.headers.get("Authorization") == "Bearer 1|token"
        answer = ANSWERS.get(self.path.removeprefix("/api/v1/")) if ok else None
        self.send_response(200 if answer is not None else 404 if ok else 401)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(answer).encode())
    def log_message(self, *args): pass
HTTPServer(("0.0.0.0", 8000), Handler).serve_forever()
PY
docker exec -d "$DIND" python3 /tmp/coolify.py
gateway="$(dsh "docker network inspect bridge -f '{{(index .IPAM.Config 0).Gateway}}'")"
r="$(api POST /imports/coolify "{\"url\":\"http://$gateway:8000\",\"token\":\"1|token\",\"serverId\":\"$server\",\"databaseIds\":[\"pgformername\"],\"serviceIds\":[\"svcformername\"],\"includeDomains\":true}")"
[ "$(status <<<"$r")" = 200 ] || fail "the import failed: $r"
db_id="$(body <<<"$r" | jq -r '.results[] | select(.kind=="database") | .serviceId // empty')"
tool_id="$(body <<<"$r" | jq -r '.results[] | select(.kind=="service") | .applicationId // empty')"
[ -n "$db_id" ] && [ -n "$tool_id" ] || fail "the import did not create both: $r"
deploy() { # deploy <services|applications> <id>
  local id state; id="$(api POST "/$1/$2/deployments" '{}' | body | jq -r .id)"
  for _ in $(seq 1 90); do
    state="$(api GET "/deployments/$id" | body | jq -r .status)"
    case "$state" in running) return 0 ;; failed|cancelled) api GET "/deployments/$id" | body | jq -c '{status, failedStep, failureMessage}' >&2; fail "the imported $1 did not deploy" ;; esac
    sleep 1
  done
  fail "the imported $1 did not finish deploying"
}
deploy services "$db_id"
deploy applications "$tool_id"
db_container="$(dsh "docker ps -q --filter label=aethera.workload=$db_id")"
network="$(dsh "docker inspect -f '{{range \$n, \$_ := .NetworkSettings.Networks}}{{println \$n}}{{end}}' $db_container" | head -n1)"
[ "$(dsh "docker run --rm --network $network postgres:17 psql 'postgres://t1:p%40ss-word@pgformername:5432/turnone' -tAc 'select 6*7'")" = 42 ] \
  || fail "the imported database does not answer under its former name with its former password"
dsh "docker run --rm --network $network postgres:17 bash -c 'exec 3<>/dev/tcp/web-svcformername/80; printf \"GET / HTTP/1.0\r\n\r\n\" >&3; cat <&3' | grep -q 'Name: from-coolify'" \
  || fail "the imported service does not answer under its former name"
wait_for "tool.test on Aethera's proxy" 20 'curl -fsS -m 2 -H "Host: tool.test" http://127.0.0.1:18080/ | grep -q "Name: from-coolify"'
[ -z "$(dsh "docker port $db_container")" ] || fail "the imported database is published on the host"
ok "an imported database and service deploy, and answer to their former names and password"

# ---------------------------------------------------------------------------------------------------------------- 3c. the cleanup
r="$(api POST /system/maintenance/run '{}')"
[ "$(status <<<"$r")" = 200 ] || fail "the maintenance did not run: $r"
wait_for "Aethera's own old image to go" 60 '! docker image inspect aethera-local/agent:0.0.1'
for _ in $(seq 1 30); do
  prunes="$(api GET '/jobs?type=server.prune' | body | jq -r '[.items[].status] | unique | join(",")')"
  case "$prunes" in *queued*|*running*) sleep 1 ;; *) break ;; esac
done
[ "$prunes" = succeeded ] || fail "a cleanup is '$prunes'"
D docker image inspect a0exampleapplication0001_api:0123abcd >/dev/null 2>&1 || fail "the cleanup removed an image of the other platform"
[ "$(build_cache)" -ge "$cache_before" ] || fail "the cleanup emptied the build cache of the other platform"
ok "the scheduled cleanup removed Aethera's old image, and no image or build cache of the other platform"

# ---------------------------------------------------------------------------------------------------------------- 4. too early
proxy_before="$(D docker inspect -f '{{.Id}}' aethera-traefik)"
r="$(api PUT "/servers/$server/proxy/ports" '{"httpPort":80,"httpsPort":443}')"
[ "$(status <<<"$r")" = 502 ] && grep -q coolify-proxy <<<"$r" || fail "taking 80 over while it is held was not refused with a reason: $r"
[ "$(D docker inspect -f '{{.Id}}' aethera-traefik)" = "$proxy_before" ] || fail "a refused port change replaced the proxy"
[ "$(api GET "/servers/$server" | body | jq -r .proxyHttpPort)" = 18080 ] || fail "a refused port was saved"
ok "80 and 443 cannot be taken over while coolify-proxy holds them; nothing changed"

# ---------------------------------------------------------------------------------------------------------------- 5. the UI's port
port_change() { # port_change <port> <expected state>
  r="$(api PUT /system/http-port "{\"port\":$1}")"
  [ "$(status <<<"$r")" = 202 ] || fail "the port change to $1 was not accepted: $r"
  wait_for "the change to port $1 ($2)" 90 "grep -q '\"state\":\"$2\",\"port\":$1' /var/lib/docker/volumes/aethera_aethera_data/_data/updater/port-status.json"
}
wait_for "an updater that can change the port" 30 "grep -q port.v1 /var/lib/docker/volumes/aethera_aethera_data/_data/updater/alive"
port_change 8080 failed
login
api GET /system/http-port | body | jq -r .message | grep "stays on port 8090" >/dev/null || fail "the refusal does not say where the UI is"
port_change 8095 "done"
UI=8095
login
[ "$(api GET /system/http-port | body | jq -r .port)" = 8095 ] || fail "the control plane does not know its new port"
dsh '! curl -fs -m 2 http://127.0.0.1:8090/ready' || fail "the old port still answers"
dsh 'grep -qx "AETHERA_PUBLIC_URL=http://127.0.0.1:8095" /opt/aethera/.env' || fail "the public address did not follow the port"
[ "$(D aethera port)" = 8095 ] || fail "'aethera port' does not print the port"
ok "the UI moved to 8095 from the API; the taken 8080 was refused and the UI stayed"

# ---------------------------------------------------------------------------------------------------------------- 6. take over
dsh 'touch /tmp/watch-stop'; sleep 1
[ -z "$(D cat /tmp/watch)" ] || fail "the other platform's site had failures while Aethera was installed next to it"
ok "old.test answered all $(D cat /tmp/watch-count) requests so far"
# The control plane was restarted for its port: ask the agent something, the stored status still says connected before it is back.
wait_for "the agent" 60 "curl -fsS -b /tmp/jar http://127.0.0.1:$UI/api/v1/servers/$server/docker/networks"
D docker rm -f coolify-proxy >/dev/null
r="$(api PUT "/servers/$server/proxy/ports" '{"httpPort":80,"httpsPort":443}')"
[ "$(status <<<"$r")" = 200 ] || fail "taking 80 and 443 over failed: $r"
wait_for "new.test on port 80" 15 'curl -fsS -m 2 -H "Host: new.test" http://127.0.0.1/ | grep -q "Host: new.test"'
[ "$(dsh "docker ps -q --filter label=aethera.workload=$app_id")" = "$container" ] || fail "the application was redeployed"
ok "Aethera's proxy holds 80 and 443; the application answers there without a redeploy"

echo "coexistence e2e: all checks passed"
