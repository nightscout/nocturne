#!/usr/bin/env bash
# Starts the published Compose bundle on Podman, the way the Podman guide of the docs site says:
# `podman compose` with Docker Compose as its provider, and DOCKER_SOCKET_PATH in .env.
#
#   as root        the bundled Caddy serves HTTPS on ports 80 and 443
#   as a user      the own-proxy override serves plain HTTP on port 8080
#
# It asserts:
#
#   - the database gets its roles from the inline init script, and the status page answers
#   - Watchtower replaces a container whose image changed, and the status page answers again
#   - podman-restart starts the stack after all of its containers stopped, as a boot does
#
# The images are :develop, which main publishes. The gateway's is served from a registry on this host,
# so that the test can publish a newer one.
#
# Changes the Podman configuration of the user that runs it, so it is meant for a throwaway machine. Requires
# systemd, podman and Docker Compose, and ports 80, 443, 5000 and 8080 free.
# Run from anywhere: [sudo] bash scripts/test-podman-compose.sh
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
bundle="$repo_root/deploy/docker-compose"
work="$(mktemp -d)"
images=ghcr.io/nightscout/nocturne
# Caddy issues a name under .localhost from its own authority, so no public certificate is needed.
domain=nocturne.localhost
registry=localhost:5000
gateway_image="$registry/nocturne-gateway:test"

if [ "$(id -u)" -eq 0 ]; then
  systemctl=(systemctl)
  units=/etc/systemd/system
  config=/etc/containers
  socket=/run/podman/podman.sock
  files=(-f docker-compose.yaml)
  ask=(-k --resolve "$domain:443:127.0.0.1" "https://$domain")
else
  export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}"
  systemctl=(systemctl --user)
  units="$HOME/.config/systemd/user"
  config="$HOME/.config/containers"
  socket="$XDG_RUNTIME_DIR/podman/podman.sock"
  files=(-f docker-compose.yaml -f docker-compose.byo-proxy.yaml)
  ask=(-H "Host: $domain" -H "X-Forwarded-Host: $domain" -H "X-Forwarded-Proto: https"
    "http://127.0.0.1:8080")
fi

compose() { (cd "$work" && podman compose "${files[@]}" "$@"); }

cleanup() {
  compose down -v >/dev/null 2>&1 || true
  podman rm -f nocturne-test-registry >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "FAIL: $*" >&2
  compose ps -a >&2 || true
  compose logs --tail 60 >&2 || true
  exit 1
}

# wait_until <seconds> <what> <command>...
wait_until() {
  local deadline=$((SECONDS + $1)) what="$2"
  shift 2
  until "$@"; do
    ((SECONDS < deadline)) || fail "$what"
    sleep 3
  done
}

# The API answers the status page, with setupRequired until the first site exists. The web app answers
# the setup page.
answers() {
  local reply
  reply="$(curl -sS --max-time 10 "${ask[@]}/api/v1/status.json" 2>/dev/null)" || return 1
  [[ "$reply" == *'"setupRequired":true'* ]] || return 1
  reply="$(curl -fsS --max-time 10 "${ask[@]}/setup" 2>/dev/null)" || return 1
  [[ "$reply" == *'<!doctype html'* ]]
}

# --- Podman, as the guide sets it up --------------------------------------------

mkdir -p "$config/registries.conf.d" "$units/podman-restart.service.d"
printf '[[registry]]\nlocation = "%s"\ninsecure = true\n' "$registry" > "$config/registries.conf.d/nocturne-test.conf"
cat > "$units/podman-restart.service.d/nocturne.conf" <<'UNIT'
[Service]
ExecStart=/usr/bin/podman start --all --filter restart-policy=unless-stopped
UNIT
"${systemctl[@]}" daemon-reload
"${systemctl[@]}" enable --now podman.socket
"${systemctl[@]}" enable podman-restart.service
[[ "$(podman compose version 2>&1)" == *"Docker Compose version"* ]] || fail "the provider of podman compose is not Docker Compose"

# --- The bundle -----------------------------------------------------------------

publish_gateway() { # generation
  printf 'FROM %s/nocturne-gateway:develop\nLABEL nocturne.test.generation=%s\n' "$images" "$1" \
    | podman build -q -t "$gateway_image" - >/dev/null
  podman push -q "$gateway_image"
}

podman run -d --name nocturne-test-registry -p 127.0.0.1:5000:5000 docker.io/library/registry:2 >/dev/null
wait_until 60 "the test registry does not answer" curl -fsS -o /dev/null "http://$registry/v2/"
publish_gateway 1

cp "$bundle"/*.yaml "$work/"
secret() { openssl rand -hex 24; }
sed -E \
  -e "s|^BASE_DOMAIN=.*|BASE_DOMAIN=$domain|" \
  -e "s|^DOCKER_SOCKET_PATH=.*|DOCKER_SOCKET_PATH=$socket|" \
  -e "s|^GATEWAY_IMAGE=.*|GATEWAY_IMAGE=$gateway_image|" \
  -e "s|^(NOCTURNE_[A-Z]+_IMAGE=.*):latest|\1:develop|" \
  -e "s|^WATCHTOWER_POLL_INTERVAL=.*|WATCHTOWER_POLL_INTERVAL=20|" \
  "$bundle/.env.example" > "$work/.env"
for name in DATA_PROTECTION_KEY INSTANCE_KEY POSTGRES_APP_PASSWORD POSTGRES_MIGRATOR_PASSWORD POSTGRES_PASSWORD POSTGRES_WEB_PASSWORD; do
  sed -i "s|^$name=.*|$name=$(secret)|" "$work/.env"
done
grep -qx "DOCKER_SOCKET_PATH=$socket" "$work/.env" || fail ".env.example has no DOCKER_SOCKET_PATH"

compose up -d || fail "the stack does not start"
wait_until 300 "the status page does not answer" answers
echo "OK: the status page answers"

# --- Watchtower -----------------------------------------------------------------

gateway_generation() {
  podman inspect --format '{{ index .Config.Labels "nocturne.test.generation" }}' "$(compose ps -q gateway 2>/dev/null)" 2>/dev/null
}
updated() { [ "$(gateway_generation)" = 2 ]; }
[ "$(gateway_generation)" = 1 ] || fail "the gateway does not run the test image"
publish_gateway 2
wait_until 180 "Watchtower did not update the gateway" updated
wait_until 120 "the status page does not answer after an update" answers
echo "OK: Watchtower updated the gateway"

# --- A restart of the server ----------------------------------------------------

running() { compose ps --status running --services 2>/dev/null | sort; }
before="$(running)"
podman stop --all >/dev/null
if answers; then fail "the status page answers with every container stopped"; fi
"${systemctl[@]}" restart podman-restart.service || fail "podman-restart.service failed"
wait_until 300 "the status page does not answer after a restart" answers
[ "$(running)" = "$before" ] || fail "a restart did not start every service: had $before, has $(running)"
echo "OK: the stack starts again after a restart"
