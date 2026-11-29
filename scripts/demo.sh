#!/usr/bin/env bash
# Runs the whole CheapHours system with simulated devices: the local stack and the api, gateway and worker roles
# from the published image (the compose profile "app"). Needs Docker with Compose v2, curl and openssl.
#
#   scripts/demo.sh         fill .env with local secrets (only values that are missing), start everything, wait
#                           until the API lists the wallbox, the car and the heat pump, and print where to go
#   scripts/demo.sh down    stop and remove the containers; the data volumes stay
#   scripts/demo.sh reset   the same, and delete the data volumes; .env stays
#   scripts/demo.sh env     only create or complete .env (for running the roles from source: docs/development.md)
#
# Exit codes: 0 done, 1 the system did not become usable in time, 2 a prerequisite is missing or bad usage.
# CHEAPHOURS_IMAGE runs another image (for example cheaphours:local); PRICES_IMPORT_ENABLED=false keeps the worker
# off the real price API; DEMO_WAIT_SECONDS (default 120) bounds each wait. scripts/demo.ps1 does the same for
# PowerShell.
set -euo pipefail

cd "$(dirname "$0")/.."

readonly API=http://localhost:5080
readonly WAIT_SECONDS=${DEMO_WAIT_SECONDS:-120}
readonly PROJECT=${COMPOSE_PROJECT_NAME:-cheaphours}

say() { printf '%s\n' "$*"; }
fail() { say "demo: $1" >&2; exit "${2:-1}"; }
compose() { docker compose --profile app "$@"; }

usage() {
  say "Usage: scripts/demo.sh [up|down|reset|env]"
  say "  up     (default) create .env if needed, start everything and wait until it is usable"
  say "  down   stop the system and keep its data"
  say "  reset  stop the system and delete its data (.env is kept)"
  say "  env    only create or complete .env"
}

check_docker() {
  command -v docker >/dev/null 2>&1 || fail "Docker is not installed: https://docs.docker.com/get-docker/" 2
  docker compose version >/dev/null 2>&1 || fail "Docker Compose v2 is needed ('docker compose version' failed)." 2
  docker info >/dev/null 2>&1 || fail "the Docker engine is not reachable. Start Docker Desktop (or the Docker service) and try again." 2
}

check_tools() {
  local tool
  for tool in curl openssl; do
    command -v "$tool" >/dev/null 2>&1 || fail "$tool is needed but not installed." 2
  done
  command -v sha256sum >/dev/null 2>&1 || command -v shasum >/dev/null 2>&1 || fail "sha256sum or shasum is needed." 2
}

sha256() {
  if command -v sha256sum >/dev/null 2>&1; then
    printf %s "$1" | sha256sum | cut -d' ' -f1
  else
    printf %s "$1" | shasum -a 256 | cut -d' ' -f1
  fi
}

# --- .env ---------------------------------------------------------------------------------------------------------

# How many random bytes a secret gets (written as hex); 0 for entries that are not generated.
secret_bytes() {
  case "$1" in
    CP_PASSWORD) echo 20 ;;
    RABBITMQ_PASSWORD | CARCLOUD_CLIENT_SECRET | CARCLOUD_SEED_REFRESH_TOKEN | HEATPUMP_SIGNING_SECRET | DEMO_API_KEY) echo 32 ;;
    *) echo 0 ;;
  esac
}

env_has() { grep -q "^$1=" .env; }

env_get() { awk -v k="$1" '{ sub(/\r$/, "") } index($0, k "=") == 1 { print substr($0, length(k) + 2); exit }' .env; }

# Sets KEY to VALUE when KEY is missing or empty; never replaces a value. Lines are written back without CR.
env_fill() {
  local key=$1 value=$2
  if env_has "$key"; then
    awk -v k="$key" -v v="$value" '{ sub(/\r$/, "") } $0 == k "=" { print k "=" v; next } { print }' .env > .env.tmp
    mv .env.tmp .env
  else
    printf '%s=%s\n' "$key" "$value" >> .env
  fi
}

prepare_env() {
  local created=false key line default bytes value
  if [ ! -f .env ]; then
    cp .env.example .env
    chmod 600 .env 2>/dev/null || true
    created=true
  fi
  # A file that does not end in a newline would glue an appended entry to its last line.
  if [ -n "$(tail -c 1 .env)" ]; then printf '\n' >> .env; fi

  # Every entry of .env.example: a missing one gets the example's default, an empty secret a fresh random value.
  while IFS= read -r line || [ -n "$line" ]; do
    line=${line%$'\r'}
    case "$line" in '' | '#'*) continue ;; esac
    key=${line%%=*}
    default=${line#*=}
    value=$(env_get "$key")
    if [ -z "$value" ]; then
      bytes=$(secret_bytes "$key")
      if [ "$bytes" -gt 0 ]; then
        env_fill "$key" "$(openssl rand -hex "$bytes")"
      elif [ -n "$default" ]; then
        env_fill "$key" "$default"
      fi
    fi
  done < .env.example

  # The hashes the roles are configured with: derived when empty, reported (never changed) when they disagree.
  fill_hash CP_PASSWORD_HASH CP_PASSWORD
  fill_hash DEMO_API_KEY_HASH DEMO_API_KEY

  if [ "$created" = true ]; then say "Created .env with fresh local secrets (git-ignored)."; fi
}

fill_hash() {
  local hash_key=$1 source_key=$2 source hash
  source=$(env_get "$source_key")
  [ -n "$source" ] || return 0
  hash=$(env_get "$hash_key")
  if [ -z "$hash" ]; then
    env_fill "$hash_key" "$(sha256 "$source")"
  elif [ "$hash" != "$(sha256 "$source")" ]; then
    say "demo: warning: $hash_key in .env is not the SHA-256 of $source_key; left unchanged." >&2
  fi
}

# --- waiting ------------------------------------------------------------------------------------------------------

give_up() {
  say "demo: $1" >&2
  say "demo: see what the roles logged: docker compose --profile app logs api gateway worker" >&2
  exit 1
}

# Runs "$2" every 2 s until it succeeds or WAIT_SECONDS pass; "$1" names the check for the failure message.
wait_for() {
  local what=$1 check=$2 deadline=$((SECONDS + WAIT_SECONDS))
  until "$check"; do
    [ "$SECONDS" -lt "$deadline" ] || give_up "$what did not happen within ${WAIT_SECONDS} s."
    sleep 2
  done
}

api_ready() { [ "$(curl -s -o /dev/null -w '%{http_code}' "$API/health/ready" || true)" = 200 ]; }

devices_listed() {
  local body
  body=$(curl -s -H "X-Api-Key: $(env_get DEMO_API_KEY)" "$API/v1/devices?limit=200" || true)
  case "$body" in *'"type":"Charger"'*) ;; *) return 1 ;; esac
  case "$body" in *'"type":"Vehicle"'*) ;; *) return 1 ;; esac
  case "$body" in *'"type":"HeatPump"'*) ;; *) return 1 ;; esac
}

car_account() {
  compose exec -T mongo mongosh cheaphours --quiet \
    --eval 'const a = db.providerAccounts.findOne({ providerId: "carcloud" }); print(a ? String(a.reconnectNeeded) : "none")' 2>/dev/null || true
}

car_account_marked() { [ "$(car_account)" = true ]; }
car_account_linked() { [ "$(car_account)" = false ]; }

# The car-cloud simulator keeps tokens in memory. Started again over stored data, it no longer knows the token the
# worker kept, so the worker's first poll marks the account reconnect-needed; a worker restart links it again with
# the configured seed (docs/walkthrough.md "Re-link the car-cloud account").
relink_car_account() {
  local deadline=$((SECONDS + 60))
  until car_account_marked; do
    [ "$SECONDS" -lt "$deadline" ] || return 0
    sleep 2
  done
  say "Linking the simulated car-cloud account again (its simulator restarted)..."
  compose restart worker >/dev/null
  wait_for "the car-cloud account being linked again" car_account_linked
}

# --- commands -----------------------------------------------------------------------------------------------------

up() {
  check_docker
  check_tools
  prepare_env

  local had_data=false car_cloud_running=false
  if [ -n "$(docker volume ls -q --filter "label=com.docker.compose.project=$PROJECT" --filter "label=com.docker.compose.volume=mongo-data")" ]; then
    had_data=true
  fi
  if [ -n "$(compose ps -q --status running car-cloud 2>/dev/null)" ]; then car_cloud_running=true; fi

  say "Starting CheapHours (the first run downloads and builds images, a few minutes)..."
  compose up -d --wait --pull missing || give_up "docker compose could not start every service (see its output above)."

  say "Waiting for the API..."
  wait_for "the API answering /health/ready" api_ready
  if [ "$had_data" = true ] && [ "$car_cloud_running" = false ]; then relink_car_account; fi
  say "Waiting for the wallbox, the car and the heat pump..."
  wait_for "the API listing a Charger, a Vehicle and a HeatPump" devices_listed

  summary
}

summary() {
  local key
  key=$(env_get DEMO_API_KEY)
  cat <<EOF

CheapHours is running.

  Owner dashboard      http://localhost:5070     paste the demo key
  API                  $API/v1
  Telemetry (Aspire)   http://localhost:18888
  RabbitMQ             http://localhost:15672    user $(env_get RABBITMQ_USER), password in .env

  Demo API key         $key
                       (DEMO_API_KEY in .env; read and execute scopes)

  Try it               curl -H "X-Api-Key: $key" $API/v1/devices
  Walkthrough          docs/walkthrough.md

  Stop                 scripts/demo.sh down     (keeps the data)
  Reset                scripts/demo.sh reset    (deletes the data, keeps .env)
EOF
}

case "${1:-up}" in
  up) up ;;
  down) check_docker; compose down ;;
  reset) check_docker; compose down -v --remove-orphans ;;
  env) check_tools; prepare_env; say ".env is complete." ;;
  -h | --help | help) usage ;;
  *) usage >&2; exit 2 ;;
esac
