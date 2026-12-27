#!/bin/sh
# aethera: operate an Aethera installation made by install.sh (installed as /usr/local/bin/aethera).
#
#   aethera status                 containers, version, health
#   aethera logs [service]         follow the logs (aethera, postgres, redis, agent, updater)
#   aethera update [--version v]   back up the database, pull the new images, restart; roll back if the new version does not come up
#   aethera backup                 write a database backup (pg_dump -Fc) to <dir>/backups
#   aethera restore <file>         restore a backup into the database (stops the control plane meanwhile)
#   aethera port [<n>]             show the host port of the UI, or move the UI to port <n> (the old port comes back if that fails)
#   aethera doctor                 run host diagnostics (Docker, stack health, .env, disk, backups, gRPC port)
#   aethera recover --kit <file> (--backup <file> | --from-s3)
#                                  restore the control plane from an encrypted ARK1 recovery kit and a backup (local or S3/R2)
#   aethera reset-password <email> [--stdin]
#                                  set a new password for a user (printed once, or read from stdin), clear the lockout, sign them out
#   aethera reset-2fa <email>      turn two-factor authentication off for a user who lost the authenticator and the recovery codes
#                                  (deletes the secret and the recovery codes, clears the lockout, signs them out; the password stays)
#   aethera backup-decrypt <in> <out>   decrypt a backup of Aethera's own database downloaded from a backup destination (AEB1);
#                                       <out> can then be given to `aethera restore`. Needs the master key of this installation.
#   aethera backup-verify <in>     verify integrity and decryption of an AEB1 backup against this installation's master key
#   aethera version                the installed version
#
# The same script runs inside the updater container ("daemon" mode): the UI's "Update" button writes a request file that it picks up.
# POSIX sh on purpose: it must run in the alpine-based updater image as well as on any host.
set -eu

DIR="${AETHERA_DIR:-/opt/aethera}"
COMPOSE_FILE="$DIR/docker-compose.yml"
ENV_FILE="$DIR/.env"
CTL="${AETHERA_CONTROL_DIR:-/data/updater}"
REPO="${AETHERA_REPO:-MihaiM21/aethera-forge}"
MODE="cli"
BACKUP_DIR="${AETHERA_BACKUP_DIR:-$DIR/backups}"
HEALTH_TIMEOUT="${AETHERA_HEALTH_TIMEOUT:-180}"
# Where a release's files (docker-compose.prod.yml, aethera-ctl.sh) are downloaded from: <base>/v<version>/<file>. A mirror or a test
# server through AETHERA_RELEASE_URL (also read from the .env, where install.sh records it).
RELEASE_URL="${AETHERA_RELEASE_URL:-}"

say() { printf '==> %s\n' "$*"; }
die() { printf 'aethera: %s\n' "$*" >&2; exit 1; }

dc() { docker compose -p aethera --project-directory "$DIR" -f "$COMPOSE_FILE" --env-file "$ENV_FILE" "$@"; }
env_get() { sed -n "s/^$1=//p" "$ENV_FILE" 2>/dev/null | tail -n1; }
env_set() {
  if grep -q "^$1=" "$ENV_FILE"; then
    (
      umask 077
      AETHERA_ENV_KEY="$1" AETHERA_ENV_VAL="$2" awk 'BEGIN{FS=OFS="="; k=ENVIRON["AETHERA_ENV_KEY"]; v=ENVIRON["AETHERA_ENV_VAL"]} $1==k {print k "=" v; next} {print}' "$ENV_FILE" > "$ENV_FILE.tmp" \
        && cat "$ENV_FILE.tmp" > "$ENV_FILE" \
        && rm -f "$ENV_FILE.tmp"
    ) || { rm -f "$ENV_FILE.tmp"; return 1; }
  else
    printf '%s=%s\n' "$1" "$2" >> "$ENV_FILE"
  fi
  chmod 0600 "$ENV_FILE" 2>/dev/null || true
}

# ---- status reporting to the control plane (daemon mode only) ------------------------------------------------------------------
report() { # report <state> <version> <message>
  [ "$MODE" = daemon ] || { say "$3"; return 0; }
  mkdir -p "$CTL"
  printf '{"state":"%s","version":"%s","message":"%s","updatedAt":"%s"}\n' "$1" "$2" "$(printf '%s' "$3" | tr -d '"\\' | tr '\n' ' ')" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$CTL/status.json.tmp"
  mv "$CTL/status.json.tmp" "$CTL/status.json"
}

require_install() {
  [ -f "$COMPOSE_FILE" ] && [ -f "$ENV_FILE" ] || die "no installation in $DIR (set AETHERA_DIR, or install with install.sh)"
  command -v docker >/dev/null 2>&1 || die "docker is not installed"
}

# ---- database backup and restore -----------------------------------------------------------------------------------------------
backup_to() { # backup_to <file>
  mkdir -p "$(dirname "$1")"
  # pg_dump runs inside the postgres container: its version always matches the server's.
  dc exec -T postgres pg_dump -U aethera -d aethera --format=custom --no-owner > "$1.partial" || { rm -f "$1.partial"; return 1; }
  [ -s "$1.partial" ] || { rm -f "$1.partial"; return 1; }
  mv "$1.partial" "$1"
}

restore_from() { # restore_from <file>
  dc exec -T postgres pg_restore -U aethera -d aethera --clean --if-exists --no-owner < "$1"
}

wait_healthy() { # wait_healthy <seconds>: the control plane answers /ready
  n=0
  while [ "$n" -lt "$1" ]; do
    if dc exec -T aethera bash -c "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /ready HTTP/1.0\r\n\r\n' >&3 && head -n1 <&3 | grep -q ' 200 '" >/dev/null 2>&1; then return 0; fi
    sleep 3; n=$((n + 3))
  done
  return 1
}

# ---- update ---------------------------------------------------------------------------------------------------------------------
latest_version() {
  command -v curl >/dev/null 2>&1 || die "curl is needed to look up the latest release (or pass --version)"
  curl -fsS --max-time 15 "https://api.github.com/repos/$REPO/releases/latest" | grep -o '"tag_name": *"[^"]*"' | head -n1 | cut -d'"' -f4 | sed 's/^v//'
}

# Pull the images of the stack at its (new) version. A registry that cannot be reached is fine if the images are already local
# (air-gapped installs, images loaded with `docker load`).
pull_or_have() {
  if dc pull --quiet aethera postgres redis >/dev/null 2>&1; then return 0; fi
  for image in $(dc config --images 2>/dev/null | grep -E "control-plane|aethera" | sort -u); do
    docker image inspect "$image" >/dev/null 2>&1 || return 1
  done
}

# Downloads the files of release <version> into <dir>: its compose file (always) and its aethera script (when it can be had).
# Fails when the compose file cannot be downloaded; an air-gapped installation has no release server and keeps its own.
fetch_release() { # fetch_release <version> <dir>
  command -v curl >/dev/null 2>&1 || return 1
  base="${RELEASE_URL:-$(env_get AETHERA_RELEASE_URL)}"
  base="${base:-https://github.com/$REPO/releases/download}"
  mkdir -p "$2"
  curl -fsSL --max-time 60 "$base/v$1/docker-compose.prod.yml" -o "$2/docker-compose.yml" 2>/dev/null && [ -s "$2/docker-compose.yml" ] || return 1
  curl -fsSL --max-time 60 "$base/v$1/aethera-ctl.sh" -o "$2/aethera-ctl.sh" 2>/dev/null && [ -s "$2/aethera-ctl.sh" ] || rm -f "$2/aethera-ctl.sh"
}

# Replaces this command with the one of the new release once the update has succeeded. Only on the host: in the updater container the
# new updater image brings its own copy.
install_ctl() { # install_ctl <new script>
  [ "$MODE" = cli ] && [ -s "$1" ] || return 0
  head -n1 "$1" | grep -q '^#!/bin/sh' || return 0 # not a script (an error page): keep the current one
  self="$(command -v "$0" 2>/dev/null || printf '%s' "$0")"
  [ -f "$self" ] && [ -w "$self" ] || return 0
  if cat "$1" > "$self.new" && chmod 0755 "$self.new"; then mv "$self.new" "$self"; else rm -f "$self.new"; fi
}

# Puts the .env and the compose file back as they were before the update started (written in place: either may be a bind mount).
restore_files() { # restore_files <ts>
  cat "$ENV_FILE.before-$1" > "$ENV_FILE"
  [ -f "$COMPOSE_FILE.before-$1" ] && cat "$COMPOSE_FILE.before-$1" > "$COMPOSE_FILE"
  return 0
}

do_update() { # do_update <version>
  target="$1"
  require_install
  current="$(env_get AETHERA_VERSION)"
  [ -n "$target" ] || die "no target version"
  say "Updating Aethera ${current:-unknown} -> $target"

  ts="$(date -u +%Y%m%d-%H%M%S)"
  dump="$BACKUP_DIR/aethera-pre-update-$ts.dump"
  report backing_up "$target" "Backing up the database to $(basename "$dump")"
  backup_to "$dump" || { report failed "$target" "The database backup failed; nothing was changed."; return 1; }
  ls -1t "$BACKUP_DIR"/aethera-pre-update-*.dump 2>/dev/null | tail -n +6 | while read -r old; do rm -f "$old"; done

  cp "$ENV_FILE" "$ENV_FILE.before-$ts"
  cp "$COMPOSE_FILE" "$COMPOSE_FILE.before-$ts"
  ls -1t "$COMPOSE_FILE".before-* 2>/dev/null | tail -n +6 | while read -r old; do rm -f "$old"; done
  env_set AETHERA_VERSION "$target"

  # A release can change the stack itself (a capability, a network alias, a new setting), not only its images: the new version runs with
  # its own compose file. One that cannot be downloaded (no release server) leaves the current file, and the update says so.
  files="$DIR/.update-$ts"
  note=""
  report pulling "$target" "Downloading the compose file of $target"
  if fetch_release "$target" "$files"; then
    if ! docker compose -p aethera --project-directory "$DIR" -f "$files/docker-compose.yml" --env-file "$ENV_FILE" config -q >/dev/null 2>&1; then
      restore_files "$ts"; rm -rf "$files"
      report failed "$target" "The compose file of $target is not valid for this installation; nothing was changed."
      return 1
    fi
    cat "$files/docker-compose.yml" > "$COMPOSE_FILE"
  else
    note=" The compose file of $target could not be downloaded; the current one was kept."
  fi

  report pulling "$target" "Pulling the images of $target"
  if ! pull_or_have; then
    restore_files "$ts"; rm -rf "$files"
    report failed "$target" "The images of $target could not be pulled and are not on this machine; nothing was changed."
    return 1
  fi

  report restarting "$target" "Restarting the control plane on $target"
  # --no-deps keeps PostgreSQL and Redis running; the agent of this machine is replaced by a matching one. The updater is last.
  dc up -d --no-deps aethera || true
  if [ -n "$(dc ps -q agent 2>/dev/null)" ]; then dc up -d --no-deps agent || true; fi

  if wait_healthy "$HEALTH_TIMEOUT"; then
    install_ctl "$files/aethera-ctl.sh"
    rm -rf "$files"
    report "done" "$target" "Aethera is running $target.$note"
    # The updater replaces itself last. `compose up` stops the container it runs in, which would kill it before the new one exists, so a
    # short-lived helper container (the same image) does it, a couple of seconds from now.
    if [ "$MODE" = daemon ]; then swap_updater; fi
    return 0
  fi

  report restarting "$target" "$target did not become healthy; restoring $current and the database backup"
  dc stop aethera >/dev/null 2>&1 || true
  restore_files "$ts"; rm -rf "$files"
  # The new version may have migrated the schema; the old one refuses to start on a newer schema, so the backup goes back first.
  restore_from "$dump" >/dev/null 2>&1 || say "warning: restoring the database backup reported errors (often harmless on a clean --clean run)"
  dc up -d --no-deps aethera || true
  if wait_healthy 90; then
    report failed "$target" "$target did not start; rolled back to $current (the database was restored from $(basename "$dump"))."
  else
    report failed "$target" "$target did not start and the rollback to $current did not come up either: see 'aethera logs aethera'. The backup is $dump."
  fi
  return 1
}

swap_updater() {
  image="$(docker inspect --format '{{.Config.Image}}' "$(hostname)" 2>/dev/null || true)"
  [ -n "$image" ] || return 0
  docker rm -f aethera-updater-swap >/dev/null 2>&1 || true
  docker run -d --rm --name aethera-updater-swap -v /var/run/docker.sock:/var/run/docker.sock -v "$DIR:$DIR" -e AETHERA_DIR="$DIR"     --entrypoint aethera "$image" swap-updater >/dev/null 2>&1 || true
}

# ---- the UI's host port (ADR 0017) -----------------------------------------------------------------------------------------------
report_port() { # report_port <state> <port> <message>
  [ "$MODE" = daemon ] || { say "$3"; return 0; }
  mkdir -p "$CTL"
  printf '{"state":"%s","port":%s,"message":"%s","updatedAt":"%s"}\n' "$1" "$2" "$(printf '%s' "$3" | tr -d '"\\' | tr '\n' ' ')" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$CTL/port-status.json.tmp"
  mv "$CTL/port-status.json.tmp" "$CTL/port-status.json"
}

current_http_port() {
  p="$(env_get AETHERA_HTTP_PORT)"
  printf '%s\n' "${p:-8080}"
}

valid_port() { # valid_port <n>
  case "$1" in ''|*[!0-9]*|0*|??????*) return 1 ;; esac
  [ "$1" -le 65535 ]
}

do_port() { # do_port <port>
  port="$1"
  valid_port "$port" || { report_port failed 0 "Not a port: a number from 1 to 65535 is needed."; return 1; }
  current="$(current_http_port)"
  if [ "$port" = "$current" ]; then report_port "done" "$port" "The UI is already on port $port."; return 0; fi
  bind="$(env_get AETHERA_HTTP_BIND)"

  # Publishing the port from a throw-away container asks the Docker daemon itself, from wherever this script runs, while the UI stays up.
  report_port applying "$port" "Checking that port $port is free"
  cid="$(dc ps -q aethera 2>/dev/null || true)"
  image="$([ -z "$cid" ] || docker inspect --format '{{.Config.Image}}' "$cid" 2>/dev/null || true)"
  [ -n "$image" ] || { report_port failed "$port" "The control plane is not running, so nothing was changed."; return 1; }
  if ! probe="$(docker run --rm --network bridge --entrypoint true -p "${bind}$port:65000" "$image" 2>&1)"; then
    case "$probe" in
      *"already allocated"*|*"already in use"*) report_port failed "$port" "Port $port is used by something else on this machine; the UI stays on port $current." ;;
      *) report_port failed "$port" "Port $port could not be tried; the UI stays on port $current. Docker said: $(printf '%s' "$probe" | tail -n1)" ;;
    esac
    return 1
  fi

  cp "$ENV_FILE" "$ENV_FILE.before-port"
  chmod 0600 "$ENV_FILE.before-port" 2>/dev/null || true
  env_set AETHERA_HTTP_PORT "$port"
  # The address in emails names the port when there is no domain.
  url="$(env_get AETHERA_PUBLIC_URL)"
  case "$url" in http://*":$current") env_set AETHERA_PUBLIC_URL "${url%":$current"}:$port" ;; esac

  report_port applying "$port" "Restarting the control plane on port $port"
  if dc up -d --no-deps aethera >/dev/null 2>&1 && wait_healthy "$HEALTH_TIMEOUT"; then
    rm -f "$ENV_FILE.before-port"
    report_port "done" "$port" "The UI is on port $port. Open that port in your firewall if it has one."
    return 0
  fi
  cat "$ENV_FILE.before-port" > "$ENV_FILE"
  rm -f "$ENV_FILE.before-port"
  dc up -d --no-deps aethera >/dev/null 2>&1 || true
  if wait_healthy 90; then report_port failed "$port" "The control plane did not start on port $port; it is back on port $current."
  else report_port failed "$port" "The control plane did not start on port $port, and not on port $current either: see 'aethera logs aethera'."; fi
  return 1
}

# ---- daemon (updater container) -------------------------------------------------------------------------------------------------
daemon() {
  MODE=daemon
  BACKUP_DIR="${AETHERA_BACKUP_DIR:-/data/backups}"
  require_install
  # The control plane runs unprivileged and must be able to drop request.json here, whoever created the folder first.
  mkdir -p "$CTL"
  chmod 1777 "$CTL"
  if grep -q '"state":"applying"' "$CTL/port-status.json" 2>/dev/null; then
    report_port failed "$(current_http_port)" "The updater was restarted during the change. The UI is set to port $(current_http_port)."
  fi
  say "Updater running; watching $CTL"
  while :; do
    # What this updater can do besides updates (UpdaterControl.PortCapability).
    printf 'port.v1\n' > "$CTL/alive"
    if [ -s "$CTL/port-request.json" ]; then
      port="$(sed -n 's/.*"port" *: *\([0-9][0-9]*\).*/\1/p' "$CTL/port-request.json" | head -n1)"
      mv "$CTL/port-request.json" "$CTL/port-request.taken"
      do_port "$port" || true
    fi
    if [ -s "$CTL/request.json" ]; then
      version="$(sed -n 's/.*"version" *: *"\([^"]*\)".*/\1/p' "$CTL/request.json" | head -n1)"
      mv "$CTL/request.json" "$CTL/request.taken"
      version="${version#v}" # image tags have no leading v (the git tag and release assets do)
      case "$version" in
        ""|*[!0-9A-Za-z.+-]*) report failed "$version" "The update request named no valid version." ;;
        *) do_update "$version" || true ;;
      esac
    fi
    sleep 5
  done
}

# ---- diagnostics & recovery ------------------------------------------------------------------------------------------------------
doc_ok=0
doc_warn=0
doc_fail=0

doc_line() { # doc_line <OK|WARN|FAIL> <name> <message>
  case "$1" in
    OK) doc_ok=$((doc_ok + 1)) ;;
    WARN) doc_warn=$((doc_warn + 1)) ;;
    FAIL) doc_fail=$((doc_fail + 1)) ;;
  esac
  printf '[%-4s] %-24s %s\n' "$1" "$2" "$3"
}

check_disk_path() { # check_disk_path <label> <path>
  [ -d "$2" ] || return 0
  pct="$(df -P "$2" 2>/dev/null | awk 'NR==2 {sub(/%/,"",$5); print $5}')"
  case "$pct" in
    ''|*[!0-9]*) doc_line WARN "$1" "could not read disk usage for $2" ;;
    *)
      if [ "$pct" -ge 92 ]; then doc_line FAIL "$1" "${pct}% used on $2"
      elif [ "$pct" -ge 85 ]; then doc_line WARN "$1" "${pct}% used on $2"
      else doc_line OK "$1" "${pct}% used on $2"
      fi
      ;;
  esac
}

do_doctor() {
  doc_ok=0; doc_warn=0; doc_fail=0
  if command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; then
    doc_line OK "docker" "daemon is reachable"
  else
    doc_line FAIL "docker" "docker is not installed or the daemon is unreachable"
    printf '\nSummary: %d ok, %d warn, %d fail\n' "$doc_ok" "$doc_warn" "$doc_fail"
    return 1
  fi

  if [ -f "$COMPOSE_FILE" ]; then doc_line OK "compose-file" "$COMPOSE_FILE"
  else doc_line FAIL "compose-file" "missing $COMPOSE_FILE"; fi

  if [ -f "$ENV_FILE" ]; then
    mode="$(stat -c '%a' "$ENV_FILE" 2>/dev/null || stat -f '%Lp' "$ENV_FILE" 2>/dev/null || printf 'unknown')"
    case "$mode" in
      600|400) doc_line OK "env-permissions" "$ENV_FILE (mode $mode)" ;;
      unknown) doc_line WARN "env-permissions" "could not determine mode of $ENV_FILE" ;;
      *) doc_line WARN "env-permissions" "$ENV_FILE has mode $mode (recommended: 600)" ;;
    esac
    if [ -n "$(env_get AETHERA_MASTER_KEY)" ]; then
      doc_line OK "master-key" "AETHERA_MASTER_KEY is set (keep an off-host copy)"
    else
      doc_line FAIL "master-key" "AETHERA_MASTER_KEY is missing in $ENV_FILE"
    fi
  else
    doc_line FAIL "env-file" "missing $ENV_FILE"
  fi

  if [ -f "$COMPOSE_FILE" ] && [ -f "$ENV_FILE" ]; then
    for svc in postgres redis aethera agent updater; do
      cid="$(dc ps -q "$svc" 2>/dev/null || true)"
      if [ -z "$cid" ]; then
        if [ "$svc" = updater ] || [ "$svc" = agent ]; then
          doc_line WARN "service:$svc" "not running (optional if disabled)"
        else
          doc_line FAIL "service:$svc" "not running"
        fi
        continue
      fi
      state="$(docker inspect --format '{{.State.Status}}{{if .State.Health}} ({{.State.Health.Status}}){{end}}' "$cid" 2>/dev/null || printf 'unknown')"
      case "$state" in
        *unhealthy*|exited*|dead*) doc_line FAIL "service:$svc" "$state" ;;
        running*) doc_line OK "service:$svc" "$state" ;;
        *) doc_line WARN "service:$svc" "$state" ;;
      esac
    done

    if dc exec -T aethera bash -c "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /ready HTTP/1.0\r\n\r\n' >&3 && head -n1 <&3 | grep -q ' 200 '" >/dev/null 2>&1; then
      doc_line OK "control-plane-ready" "/ready returned HTTP 200"
    else
      doc_line FAIL "control-plane-ready" "/ready did not return HTTP 200"
    fi

    if dc exec -T postgres sh -c "command -v pg_dump >/dev/null 2>&1 && command -v pg_restore >/dev/null 2>&1" >/dev/null 2>&1; then
      doc_line OK "pg-tools" "pg_dump and pg_restore available in postgres container"
    else
      doc_line WARN "pg-tools" "pg_dump or pg_restore unavailable in postgres container"
    fi

    if dc port aethera 9443 >/dev/null 2>&1; then
      doc_line OK "grpc-port" "container port 9443 is published"
    else
      doc_line WARN "grpc-port" "container port 9443 is not published by aethera container"
    fi

    if dc exec -T aethera bash -c "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /api/v1/auth/setup HTTP/1.0\r\n\r\n' >&3 && cat <&3 | grep -q '\"setupRequired\":true,\"tokenRequired\":false'" >/dev/null 2>&1; then
      doc_line FAIL "first-run-setup" "no owner yet and no setup token: anyone who reaches the UI can take it over. Register now, or set AETHERA_SETUP_TOKEN"
    else
      doc_line OK "first-run-setup" "not open to strangers"
    fi
  fi

  if [ -n "$(env_get AETHERA_DOMAIN)" ]; then
    if [ -n "$(env_get AETHERA_HTTP_BIND)" ]; then
      doc_line OK "http-port" "the plain HTTP port listens on $(env_get AETHERA_HTTP_BIND | sed 's/:$//') only"
    else
      doc_line WARN "http-port" "the UI is also served over plain HTTP on port $(env_get AETHERA_HTTP_PORT). Once https://$(env_get AETHERA_DOMAIN) works, set AETHERA_HTTP_BIND=127.0.0.1: in $ENV_FILE and run 'docker compose up -d aethera'"
    fi
    [ -n "$(env_get AETHERA_ACME_EMAIL)" ] || doc_line WARN "https" "no AETHERA_ACME_EMAIL: unless it is set in the UI, the domain has no trusted certificate"
  else
    doc_line WARN "https" "no AETHERA_DOMAIN: unless one is set in the UI, sign-ins travel over plain HTTP"
  fi

  check_disk_path "disk:install" "$DIR"
  check_disk_path "disk:docker" "/var/lib/docker"

  if [ -d "$BACKUP_DIR" ]; then
    # POSIX/BusyBox-safe newest dump lookup (avoid GNU find -printf).
    newest_file=""
    newest_ts=0
    for f in "$BACKUP_DIR"/aethera-*.dump; do
      [ -f "$f" ] || continue
      ts="$(stat -c '%Y' "$f" 2>/dev/null || stat -f '%m' "$f" 2>/dev/null || printf '0')"
      case "$ts" in ''|*[!0-9]*) ts=0 ;; esac
      if [ -z "$newest_file" ] || [ "$ts" -gt "$newest_ts" ]; then
        newest_file="$f"
        newest_ts="$ts"
      fi
    done
    if [ -n "$newest_file" ]; then
      if [ "$newest_ts" -gt 0 ]; then
        now_s="$(date +%s)"
        age_h=$(( (now_s - newest_ts) / 3600 ))
        if [ "$age_h" -gt 48 ]; then
          doc_line WARN "local-backups" "newest host backup is ${age_h}h old ($newest_file)"
        else
          doc_line OK "local-backups" "newest host backup is ${age_h}h old ($newest_file)"
        fi
      else
        doc_line OK "local-backups" "backup files found in $BACKUP_DIR"
      fi
    else
      doc_line WARN "local-backups" "no aethera-*.dump files in $BACKUP_DIR (check in-container /data/backups and off-site S3 backups)"
    fi
  else
    doc_line WARN "local-backups" "$BACKUP_DIR does not exist yet"
  fi

  printf '\nSummary: %d ok, %d warn, %d fail\n' "$doc_ok" "$doc_warn" "$doc_fail"
  [ "$doc_fail" -eq 0 ]
}

json_read_kit() { # json_read_kit <file> <dot.path>
  if command -v jq >/dev/null 2>&1; then
    jq -r --arg p "$2" '($p | split(".")) as $k | getpath($k) | if . == null then empty else . end' "$1"
  elif command -v python3 >/dev/null 2>&1; then
    python3 -c '
import json, sys
with open(sys.argv[1], "r", encoding="utf-8") as f:
    cur = json.load(f)
for part in sys.argv[2].split("."):
    if isinstance(cur, dict) and part in cur and cur[part] is not None:
        cur = cur[part]
    else:
        sys.exit(0)
if isinstance(cur, bool):
    print("true" if cur else "false")
else:
    print(cur)
' "$1" "$2"
  else
    die "jq or python3 is required to parse the decrypted recovery kit"
  fi
}

json_dump_keyring_env() { # json_dump_keyring_env <kit.json> <out.env>
  if command -v jq >/dev/null 2>&1; then
    jq -r '(.masterKeys // {}) | to_entries | sort_by(.key | tonumber) | .[] | "Aethera__Security__MasterKeys__" + .key + "=" + .value' "$1" > "$2"
  elif command -v python3 >/dev/null 2>&1; then
    python3 -c '
import json, sys
with open(sys.argv[1], "r", encoding="utf-8") as f:
    data = json.load(f)
keys = data.get("masterKeys") or {}
with open(sys.argv[2], "w", encoding="utf-8") as out:
    for k in sorted(keys, key=lambda x: int(x)):
        out.write(f"Aethera__Security__MasterKeys__{k}={keys[k]}\n")
' "$1" "$2"
  else
    die "jq or python3 is required to parse the decrypted recovery kit"
  fi
}

do_recover() {
  kit=""
  backup_file=""
  from_s3=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --kit) kit="${2:?--kit needs a file path}"; shift 2 ;;
      --backup) backup_file="${2:?--backup needs a file path}"; shift 2 ;;
      --from-s3) from_s3=1; shift ;;
      *) die "unknown option for recover: $1" ;;
    esac
  done
  require_install
  [ -n "$kit" ] && [ -f "$kit" ] || die "usage: aethera recover --kit <recovery-kit.ark> (--backup <file.pgdump.aeb> | --from-s3)"
  if [ "$from_s3" -eq 1 ] && [ -n "$backup_file" ]; then die "pass either --backup or --from-s3, not both"; fi
  if [ "$from_s3" -eq 0 ] && [ -z "$backup_file" ]; then die "pass either --backup <file.pgdump.aeb> or --from-s3"; fi
  if [ -n "$backup_file" ] && [ ! -f "$backup_file" ]; then die "backup file not found: $backup_file"; fi
  if ! command -v jq >/dev/null 2>&1 && ! command -v python3 >/dev/null 2>&1; then
    die "jq or python3 is required on the host to read the decrypted recovery kit"
  fi

  if [ -z "${AETHERA_RECOVERY_PASSPHRASE:-}" ]; then
    if [ -t 0 ]; then
      printf 'Recovery kit passphrase: ' >&2
      stty -echo 2>/dev/null || true
      IFS= read -r AETHERA_RECOVERY_PASSPHRASE || true
      stty echo 2>/dev/null || true
      printf '\n' >&2
    else
      IFS= read -r AETHERA_RECOVERY_PASSPHRASE || true
    fi
  fi
  [ -n "${AETHERA_RECOVERY_PASSPHRASE:-}" ] || die "recovery kit passphrase is required (prompt or AETHERA_RECOVERY_PASSPHRASE)"
  export AETHERA_RECOVERY_PASSPHRASE

  workdir="$(mktemp -d)"
  chmod 0700 "$workdir"
  trap 'rm -rf "$workdir"' EXIT
  trap 'stty echo 2>/dev/null || true; exit 130' INT
  trap 'stty echo 2>/dev/null || true; exit 143' TERM

  say "Decrypting recovery kit"
  kit_json="$workdir/kit.json"
  dc run --rm -T --no-deps -e AETHERA_RECOVERY_PASSPHRASE --entrypoint dotnet aethera Aethera.Api.dll recovery-kit-decrypt - - < "$kit" > "$kit_json" \
    || die "could not decrypt the recovery kit (wrong passphrase, or file is damaged)"
  [ -s "$kit_json" ] || die "decrypted recovery kit is empty"

  mk_ver="$(json_read_kit "$kit_json" "masterKeyVersion")"
  [ -n "$mk_ver" ] || mk_ver="1"
  master_key="$(json_read_kit "$kit_json" "masterKeys.$mk_ver")"
  [ -n "$master_key" ] || die "recovery kit does not contain masterKeys.$mk_ver"
  ca_fp="$(json_read_kit "$kit_json" "caFingerprintSha256")"
  pub_ep="$(json_read_kit "$kit_json" "publicEndpoint")"

  keyring_env="$workdir/keyring.env"
  (umask 077; json_dump_keyring_env "$kit_json" "$keyring_env")
  key_count="$(grep -c '^Aethera__Security__MasterKeys__' "$keyring_env" 2>/dev/null || printf '0')"

  export AETHERA_MASTER_KEY="$master_key"
  export Aethera__Security__MasterKeyVersion="$mk_ver"
  export Aethera__Security__CurrentMasterKeyVersion="$mk_ver"

  if [ "$from_s3" -eq 1 ]; then
    AETHERA_S3_ENDPOINT="${AETHERA_S3_ENDPOINT:-$(json_read_kit "$kit_json" "backupDestination.endpoint")}"
    AETHERA_S3_REGION="${AETHERA_S3_REGION:-$(json_read_kit "$kit_json" "backupDestination.region")}"
    AETHERA_S3_BUCKET="${AETHERA_S3_BUCKET:-$(json_read_kit "$kit_json" "backupDestination.bucket")}"
    AETHERA_S3_PREFIX="${AETHERA_S3_PREFIX:-$(json_read_kit "$kit_json" "backupDestination.pathPrefix")}"
    AETHERA_S3_ACCESS_KEY_ID="${AETHERA_S3_ACCESS_KEY_ID:-$(json_read_kit "$kit_json" "backupDestination.accessKeyId")}"
    AETHERA_S3_SECRET_ACCESS_KEY="${AETHERA_S3_SECRET_ACCESS_KEY:-$(json_read_kit "$kit_json" "backupDestination.secretAccessKey")}"
    AETHERA_S3_FORCE_PATH_STYLE="${AETHERA_S3_FORCE_PATH_STYLE:-$(json_read_kit "$kit_json" "backupDestination.forcePathStyle")}"
    [ -n "$AETHERA_S3_ENDPOINT" ] && [ -n "$AETHERA_S3_BUCKET" ] && [ -n "$AETHERA_S3_ACCESS_KEY_ID" ] && [ -n "$AETHERA_S3_SECRET_ACCESS_KEY" ] \
      || die "missing S3 settings for --from-s3 (include them in the recovery kit or pass AETHERA_S3_ENDPOINT/BUCKET/ACCESS_KEY_ID/SECRET_ACCESS_KEY)"
    export AETHERA_S3_ENDPOINT AETHERA_S3_REGION AETHERA_S3_BUCKET AETHERA_S3_PREFIX AETHERA_S3_ACCESS_KEY_ID AETHERA_S3_SECRET_ACCESS_KEY AETHERA_S3_FORCE_PATH_STYLE

    say "Downloading the latest control-plane backup from $AETHERA_S3_BUCKET"
    backup_file="$workdir/backup.pgdump.aeb"
    dc run --rm -T --no-deps \
      -e AETHERA_S3_ENDPOINT -e AETHERA_S3_REGION -e AETHERA_S3_BUCKET -e AETHERA_S3_PREFIX \
      -e AETHERA_S3_ACCESS_KEY_ID -e AETHERA_S3_SECRET_ACCESS_KEY -e AETHERA_S3_FORCE_PATH_STYLE \
      --entrypoint dotnet aethera Aethera.Api.dll backup-download latest - > "$backup_file" \
      || die "could not download backup from S3"
    [ -s "$backup_file" ] || die "downloaded backup is empty"
  fi

  say "Decrypting database backup"
  dump_file="$workdir/backup.dump"
  docker compose -p aethera --project-directory "$DIR" -f "$COMPOSE_FILE" --env-file "$ENV_FILE" \
    run --rm -T --no-deps --env-from-file "$keyring_env" \
    -e AETHERA_MASTER_KEY -e Aethera__Security__MasterKeyVersion -e Aethera__Security__CurrentMasterKeyVersion \
    --entrypoint dotnet aethera Aethera.Api.dll backup-decrypt - - < "$backup_file" > "$dump_file" 2>/dev/null \
    || dc run --rm -T --no-deps \
      -e AETHERA_MASTER_KEY -e Aethera__Security__MasterKeyVersion -e Aethera__Security__CurrentMasterKeyVersion \
      --entrypoint dotnet aethera Aethera.Api.dll backup-decrypt - - < "$backup_file" > "$dump_file" \
    || die "could not decrypt the backup with the recovery kit's master key"
  [ -s "$dump_file" ] || die "decrypted database backup is empty"

  # Update .env only after download and decryption have both succeeded.
  ts="$(date -u +%Y%m%d-%H%M%S)"
  (umask 077; cp "$ENV_FILE" "$ENV_FILE.before-recover-$ts")
  chmod 0600 "$ENV_FILE.before-recover-$ts"
  env_set AETHERA_MASTER_KEY "$master_key"
  env_set AETHERA_MASTER_KEY_VERSION "$mk_ver"
  env_set AETHERA_CURRENT_MASTER_KEY_VERSION "$mk_ver"

  say "Starting database services and restoring backup"
  dc up -d postgres redis
  pg_wait=0
  pg_ready=0
  while [ "$pg_wait" -lt 60 ]; do
    if dc exec -T postgres pg_isready -U aethera -d aethera >/dev/null 2>&1; then pg_ready=1; break; fi
    sleep 2; pg_wait=$((pg_wait + 2))
  done
  [ "$pg_ready" -eq 1 ] || die "postgres did not become ready within 60s (see 'aethera logs postgres')"
  dc stop aethera >/dev/null 2>&1 || true
  restore_from "$dump_file"
  dc up -d aethera
  if wait_healthy "$HEALTH_TIMEOUT"; then
    say "Recovery complete."
    [ -n "$ca_fp" ] && say "Internal CA fingerprint: $ca_fp"
    [ -n "$pub_ep" ] && say "Expected agent endpoint: $pub_ep (ensure DNS points to this server so agents reconnect)"
    say "Previous .env saved as $ENV_FILE.before-recover-$ts"
    if [ "$key_count" -gt 1 ]; then
      (umask 077; cp "$keyring_env" "$DIR/keyring.env")
      chmod 0600 "$DIR/keyring.env"
      say "Multiple master key versions ($key_count) detected: saved to $DIR/keyring.env (mode 0600). Wire it into the control-plane environment (Aethera__Security__MasterKeys__<v>) to keep older backups and rotated secrets readable."
    fi
  else
    die "database restored, but control plane did not become healthy within ${HEALTH_TIMEOUT}s (see 'aethera logs aethera')"
  fi
}

# ---- commands -------------------------------------------------------------------------------------------------------------------
cmd="${1:-help}"
[ $# -gt 0 ] && shift
case "$cmd" in
  daemon) daemon ;;
  doctor) do_doctor ;;
  recover) do_recover "$@" ;;
  swap-updater) require_install; sleep 3; dc up -d --no-deps updater ;;
  status)
    require_install
    say "Version $(env_get AETHERA_VERSION)"
    dc ps
    ;;
  version) require_install; env_get AETHERA_VERSION ;;
  logs) require_install; dc logs -f --tail 100 "$@" ;;
  backup)
    require_install
    file="$BACKUP_DIR/aethera-manual-$(date -u +%Y%m%d-%H%M%S).dump"
    backup_to "$file" || die "the backup failed"
    say "Backup written: $file"
    ;;
  restore)
    require_install
    [ $# -eq 1 ] && [ -f "$1" ] || die "usage: aethera restore <backup file>"
    say "Stopping the control plane and restoring $1 (the current data is replaced)"
    dc stop aethera
    restore_from "$1"
    dc up -d aethera
    say "Restored. The control plane is starting."
    ;;
  reset-password)
    # Runs a verb of the API binary inside the control-plane container (the database is reached with the container's own settings).
    # Needs access to Docker, i.e. root: whoever can run this can already read the database and the .env.
    require_install
    [ "$(id -u)" -eq 0 ] || die "reset-password needs root: run it with sudo"
    [ $# -ge 1 ] || die "usage: aethera reset-password <email> [--stdin]   (--stdin reads the new password from standard input)"
    dc exec -T aethera dotnet Aethera.Api.dll reset-password "$@"
    ;;
  reset-2fa)
    require_install
    [ "$(id -u)" -eq 0 ] || die "reset-2fa needs root: run it with sudo"
    [ $# -eq 1 ] || die "usage: aethera reset-2fa <email>"
    dc exec -T aethera dotnet Aethera.Api.dll reset-2fa "$1"
    ;;
  backup-decrypt)
    require_install
    [ $# -eq 2 ] && [ -f "$1" ] || die "usage: aethera backup-decrypt <encrypted backup file> <output file>"
    # Runs in the control plane container, which has the master key; the file is piped through, so nothing needs mounting.
    dc exec -T aethera dotnet Aethera.Api.dll backup-decrypt - - < "$1" > "$2.partial" || { rm -f "$2.partial"; die "could not decrypt $1 (wrong master key, or the file is damaged or incomplete)"; }
    mv "$2.partial" "$2"
    say "Decrypted: $2 (restore it with: aethera restore $2)"
    ;;
  backup-verify)
    require_install
    [ $# -eq 1 ] && [ -f "$1" ] || die "usage: aethera backup-verify <encrypted backup file>"
    dc exec -T aethera dotnet Aethera.Api.dll backup-verify - < "$1" || die "backup verification failed for $1"
    say "Verified: $1"
    ;;
  update)
    target=""
    while [ $# -gt 0 ]; do
      case "$1" in
        --version) target="${2:?--version needs a value}"; shift 2 ;;
        *) die "unknown option: $1" ;;
      esac
    done
    require_install
    [ -n "$target" ] || target="$(latest_version)"
    [ -n "$target" ] || die "could not determine the latest release"
    target="${target#v}" # --version v0.1.0-rc.2 and 0.1.0-rc.2 both work: image tags have no leading v
    case "$target" in
      *[!0-9A-Za-z.+-]*|"") die "invalid version: $target" ;;
    esac
    if [ "$target" = "$(env_get AETHERA_VERSION)" ]; then say "Already on $target."; exit 0; fi
    do_update "$target"
    ;;
  port)
    require_install
    [ $# -le 1 ] || die "usage: aethera port [<n>]"
    if [ $# -eq 0 ]; then current_http_port; exit 0; fi
    do_port "$1"
    ;;
  help|-h|--help) sed -n '2,23p' "$0" ;;
  *) die "unknown command: $cmd (try 'aethera help')" ;;
esac
