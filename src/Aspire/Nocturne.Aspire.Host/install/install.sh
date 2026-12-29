#!/usr/bin/env bash
# Nocturne on a Linux server that has systemd. Run as root on the server:
#
#   curl -fsSL @@SOURCE_REPOSITORY@@/releases/latest/download/install.sh -o install.sh
#   sudo BASE_DOMAIN=nocturne.example.com bash install.sh
#
# Installs Docker when it is absent, downloads the Nocturne release bundle to
# /opt/nocturne, generates the keys and passwords, waits for DNS and starts the
# stack. With EDGE=proxy it leaves HTTPS to a reverse proxy you already run. It
# installs itself as /usr/local/sbin/nocturne-up with a systemd unit, so the stack
# comes back after a reboot.
#
# Re-running is the answer to any failure: every step checks before it acts.
#
# Optional environment:
#   BASE_DOMAIN        the domain Nocturne answers on (asked for when unset; remembered)
#   EDGE               who answers HTTPS (remembered; default caddy):
#                        caddy  the bundled Caddy, on ports 80 and 443, with Let's Encrypt
#                               certificates; the DNS records must point at this server
#                        proxy  your own reverse proxy (nginx, Traefik, a Cloudflare Tunnel),
#                               which forwards to plain HTTP on the proxy port (PROXY_PORT) here
#   PROXY_BIND         with EDGE=proxy, the address the proxy port listens on (remembered; default
#                      127.0.0.1). The proxy port skips the proxy: for a proxy on another machine,
#                      give the LAN address of this server
#   PROXY_PORT         with EDGE=proxy, the port the proxy forwards to (remembered; default @@PROXY_PORT@@).
#                      Set it when another program on this server holds port @@PROXY_PORT@@
#   DUCKDNS_TOKEN      DuckDNS account token, for a BASE_DOMAIN under duckdns.org; the record
#                      is then set for you (asked for, hidden, when unset and run interactively).
#                      The server keeps it in /opt/nocturne/install.env, which only root can read,
#                      and moves the record when its public address changes. It is not kept with
#                      EDGE=proxy, or with a PUBLIC_IP you give, which does not change. To stop,
#                      delete its value there
#   PUBLIC_IP          this server's public IPv4 address (default: detected)
#   NOCTURNE_VERSION   release bundle to install (default: latest): the compose file, not
#                      the images, which .env pins and Watchtower keeps current
#   DNS_WAIT_MINUTES   how long to wait for your DNS records before handing over to the
#                      systemd unit, which keeps waiting (default 10). The script then
#                      exits with status 3
#   NOCTURNE_NO_PROMPT set to 1 to ask nothing, even with a terminal: what would be asked
#                      for is then taken as unset
#
# Modes:
#   (none)        install or repair, as described above
#   --converge    bring the server to the state in /opt/nocturne/install.env and ask nothing.
#                 This is what the systemd unit runs.
#   --duckdns     move the DuckDNS record to this server's public address if that has changed.
#                 This is what the systemd timer runs.
#
# Another installer can use this file as a library: with NOCTURNE_INSTALL_LIB set,
# sourcing it defines the functions and runs nothing.

set -euo pipefail

INSTALL_DIR=/opt/nocturne
INSTALL_ENV="$INSTALL_DIR/install.env"
SELF_PATH=/usr/local/sbin/nocturne-up
UNIT_PATH=/etc/systemd/system/nocturne.service
DUCKDNS_UNIT_PATH=/etc/systemd/system/nocturne-duckdns.service
DUCKDNS_TIMER_PATH=/etc/systemd/system/nocturne-duckdns.timer
# The address this server last gave DuckDNS. The record moves when the server's address leaves this
# one, not whenever the record differs, or a server you moved Nocturne away from would take it back.
DUCKDNS_ADDRESS="$INSTALL_DIR/duckdns.address"
RELEASES=@@SOURCE_REPOSITORY@@/releases
# Empty when this script was piped into bash.
SCRIPT_FILE="${BASH_SOURCE[0]:-}"
# The oldest Docker Compose that reads the release bundle.
MIN_COMPOSE=2.23.1
DEFAULT_PROXY_PORT=@@PROXY_PORT@@
# The exit status of a run that stopped only to wait for DNS, which the systemd unit carries on with.
DNS_PENDING=3
# The exit status of a run the bundle check refused, so the install keeps the settings it had.
SETTINGS_REFUSED=4
LOCK_FILE=/var/lock/nocturne-up.lock

# The secret parameters of the Aspire AppHost that a deployment form shows.
GENERATED_SECRETS=(@@GENERATED_SECRETS@@)

log()  { printf '\n\033[1;34m==>\033[0m %s\n' "$*"; }
info() { printf '    %s\n' "$*"; }
fail() { local status="$1"; shift; printf '\n\033[1;31merror:\033[0m %s\n' "$*" >&2; exit "$status"; }
die()  { fail 1 "$@"; }
warn() { printf '\n\033[1;33mwarning:\033[0m %s\n' "$*" >&2; }

# ── Asking
# Piped into bash, stdin is the script, so questions go to the terminal itself.

ask_source() {
  if [[ "${NOCTURNE_NO_PROMPT:-}" == 1 ]]; then
    return 0
  elif [[ -t 0 ]]; then
    printf '/dev/stdin'
  elif { : < /dev/tty; } 2>/dev/null; then
    printf '/dev/tty'
  fi
}
can_ask() { [[ -n "$(ask_source)" ]]; }

# ── Domain and release

is_domain() { [[ "$1" =~ ^@@DOMAIN_PATTERN@@$ ]]; }

is_ipv4() {
  local ip="$1" part
  [[ "$ip" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]] || return 1
  for part in ${ip//./ }; do
    # Docker refuses a leading zero, which other tools read as octal.
    [[ "$part" == 0 || "$part" != 0* ]] && (( part <= 255 )) || return 1
  done
}

# Stops on a DNS_WAIT_MINUTES that is not a whole number of minutes. Unset means the default.
require_dns_wait() {
  [[ -z "${DNS_WAIT_MINUTES:-}" || "$DNS_WAIT_MINUTES" =~ ^(0|[1-9][0-9]{0,3})$ ]] \
    || die "DNS_WAIT_MINUTES must be a whole number of minutes, such as 10, not $DNS_WAIT_MINUTES"
}

# Stops on a PUBLIC_IP that is not an IPv4 address. Unset means detected.
require_public_ip() {
  [[ -z "${PUBLIC_IP:-}" ]] || is_ipv4 "$PUBLIC_IP" \
    || die "PUBLIC_IP must be the public IPv4 address of this server, such as 203.0.113.7, not $PUBLIC_IP"
}

require_bind_address() {
  is_ipv4 "$1" \
    || die "PROXY_BIND must be an IPv4 address of this server, such as 127.0.0.1 or 0.0.0.0, not $1"
}

# Gives NOCTURNE_VERSION the v of a release tag when it lacks one, or stops. Unset, or latest,
# means the latest release.
normalise_version() {
  local given="${NOCTURNE_VERSION:-}"
  [[ "${given,,}" != latest ]] || NOCTURNE_VERSION=""
  [[ -n "${NOCTURNE_VERSION:-}" ]] || return 0
  [[ "$NOCTURNE_VERSION" == v* ]] || NOCTURNE_VERSION="v$NOCTURNE_VERSION"
  [[ "$NOCTURNE_VERSION" =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] \
    || die "NOCTURNE_VERSION must be a release, such as v0.5.0, or latest, not \"$given\""
}

# Sets BASE_DOMAIN to its lower-case form, or stops.
normalise_domain() {
  BASE_DOMAIN="${BASE_DOMAIN,,}"
  is_domain "$BASE_DOMAIN" \
    || die "BASE_DOMAIN must be a domain name with at least two labels, not an IP address"
}

normalise_edge() {
  EDGE="${EDGE:-caddy}"
  EDGE="${EDGE,,}"
  [[ "$EDGE" == caddy || "$EDGE" == proxy ]] \
    || die "EDGE must be caddy (the bundled HTTPS) or proxy (your own reverse proxy), not $EDGE"
  # The proxy port skips the proxy, so it listens only where the proxy is unless told otherwise.
  PROXY_BIND="${PROXY_BIND:-127.0.0.1}"
  require_bind_address "$PROXY_BIND"
  PROXY_PORT="${PROXY_PORT:-$DEFAULT_PROXY_PORT}"
  require_proxy_port "$PROXY_PORT"
}

require_proxy_port() {
  [[ "$1" =~ ^[1-9][0-9]{0,4}$ && "$1" -le 65535 ]] \
    || die "PROXY_PORT must be a port number from 1 to 65535, such as $DEFAULT_PROXY_PORT, not $1"
}

gateway_host() { [[ "$PROXY_BIND" == 0.0.0.0 ]] && printf '127.0.0.1' || printf '%s' "$PROXY_BIND"; }

compose_files() {
  printf '%s\n' docker-compose.yaml
  [[ "$EDGE" != proxy ]] || printf '%s\n' docker-compose.byo-proxy.yaml
}

lan_ip() { hostname -I 2>/dev/null | awk '{print $1}'; }

latest_version() {
  # The redirect target of /releases/latest names the tag without touching the rate-limited API.
  local version
  version=$(curl -fsS -o /dev/null -w '%{redirect_url}' "$RELEASES/latest" | sed 's|.*/tag/||') || version=""
  [[ "$version" == v* ]] || die "could not look up the latest Nocturne release; set NOCTURNE_VERSION"
  printf '%s' "$version"
}

# Sets NOCTURNE_VERSION to the release asked for, or to the latest. Stops on a release without a
# compose bundle, which releases before v0.3 lack. A lookup that fails is left to the download,
# which retries until the network is up.
resolve_version() {
  normalise_version
  if [[ -z "${NOCTURNE_VERSION:-}" ]]; then
    NOCTURNE_VERSION=$(latest_version)
    return 0
  fi
  local code
  code=$(curl -sS -o /dev/null -w '%{http_code}' --max-time 30 \
    "$RELEASES/download/$NOCTURNE_VERSION/docker-compose.yaml" 2>/dev/null) || return 0
  [[ "$code" != 404 ]] \
    || die "Nocturne has no release $NOCTURNE_VERSION with a compose bundle. The releases are listed at $RELEASES"
}

detect_public_ip() {
  local url ip
  for url in https://checkip.amazonaws.com https://api.ipify.org https://ipv4.icanhazip.com; do
    ip=$(curl -4fsS --max-time 10 "$url" 2>/dev/null | tr -d '[:space:]') || continue
    if [[ "$ip" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]]; then
      printf '%s' "$ip"
      return 0
    fi
  done
  return 1
}

# ── DNS
# These read BASE_DOMAIN and PUBLIC_IP.

resolves_to_ip() { grep -qx "$PUBLIC_IP" < <(getent ahostsv4 "$1" 2>/dev/null | awk '{print $1}'); }

# The second name stands for the wildcard record.
dns_ready() { resolves_to_ip "$BASE_DOMAIN" && resolves_to_ip "dns-check.$BASE_DOMAIN"; }

# DuckDNS answers every name below yourname.duckdns.org with yourname's address,
# so one record covers the apex and the wildcard, and BASE_DOMAIN may sit at any
# depth under it. Prints nothing for a domain that is not under duckdns.org.
duckdns_name() {
  [[ "$BASE_DOMAIN" == *.duckdns.org ]] || return 0
  local name="${BASE_DOMAIN%.duckdns.org}"
  printf '%s' "${name##*.}"
}

# Returns 0 on OK, 1 on KO, 2 when DuckDNS did not answer, as when a proxy sends an error page.
# The token goes in on stdin, as an argument would show in ps; every caller checks its shape
# first, so it needs no quoting.
duckdns_update() {
  local out
  out=$(curl -sS --max-time 30 -G "https://www.duckdns.org/update" -K - \
    --data-urlencode "domains=$(duckdns_name)" "$@" <<< "data-urlencode = \"token=$DUCKDNS_TOKEN\"" 2>/dev/null) || return 2
  case "$out" in
    OK*) return 0 ;;
    KO*) return 1 ;;
    *) return 2 ;;
  esac
}

is_duckdns_token() { [[ "$1" =~ ^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$ ]]; }

not_a_duckdns_token() {
  warn "that is not a DuckDNS token. It is the value labelled token at the top of duckdns.org once you are signed in, shaped like 01234567-89ab-cdef-0123-456789abcdef."
}

duckdns_refused() {
  warn "DuckDNS refused the update. Check the token is the one shown on duckdns.org, and that $(duckdns_name) is listed under your domains there."
}

# Points the name at this server, or says why it could not: 1 for the token or the name, 2 when
# DuckDNS could not be reached.
duckdns_records() {
  local status=0
  if ! is_duckdns_token "$DUCKDNS_TOKEN"; then
    not_a_duckdns_token
    return 1
  fi
  # A name that once pointed at a home connection may still carry an IPv6
  # address, which certificate validation would follow instead of this server.
  duckdns_update --data-urlencode "clear=true" || status=$?
  if (( status == 0 )); then
    duckdns_update --data-urlencode "ip=$PUBLIC_IP" || status=$?
  fi
  case "$status" in
    0) info "$BASE_DOMAIN and *.$BASE_DOMAIN point at $PUBLIC_IP" ;;
    2) warn "could not reach duckdns.org." ; return 2 ;;
    *) duckdns_refused; return 1 ;;
  esac
}

# Decides whether this server remembers the token of an install run: only one DuckDNS did not
# refuse, and only for an address that can change. $1 is the PUBLIC_IP the caller gave, if any.
settle_duckdns_token() {
  local status=0
  [[ -n "${DUCKDNS_TOKEN:-}" ]] || return 0
  if [[ -n "$1" || -z "$(duckdns_name)" ]]; then
    DUCKDNS_TOKEN=
    return 0
  fi
  if ! is_duckdns_token "$DUCKDNS_TOKEN"; then
    not_a_duckdns_token
    status=1
  else
    duckdns_update --data-urlencode "ip=$PUBLIC_IP" || status=$?
    (( status != 1 )) || duckdns_refused
  fi
  if (( status == 1 )); then
    DUCKDNS_TOKEN=
    return 0
  fi
  info "This server keeps the token in $INSTALL_ENV, which only root can read, and moves the"
  info "record when its public address changes."
}

# Moves the record when this server's public address is not the one it last gave DuckDNS, and
# leaves the detected address in PUBLIC_IP. Does nothing without a remembered token. Returns 1 for
# the token or the name, 2 when the network is at fault.
refresh_duckdns() {
  [[ -n "${DUCKDNS_TOKEN:-}" && "$EDGE" == caddy && -n "$(duckdns_name)" ]] || return 0
  local detected status=0
  if ! is_duckdns_token "$DUCKDNS_TOKEN"; then
    not_a_duckdns_token
    return 1
  fi
  if ! detected=$(detect_public_ip); then
    warn "could not find this server's public IP address, so the DuckDNS record stays as it is."
    return 2
  fi
  PUBLIC_IP="$detected"
  [[ "$(cat "$DUCKDNS_ADDRESS" 2>/dev/null)" != "$PUBLIC_IP" ]] || return 0
  duckdns_update --data-urlencode "ip=$PUBLIC_IP" || status=$?
  case "$status" in
    0) ;;
    2) warn "could not reach duckdns.org."; return 2 ;;
    *)
      duckdns_refused
      # For this process only, so a wait for DNS does not send it again every 30 seconds.
      DUCKDNS_TOKEN=
      return 1
      ;;
  esac
  printf '%s\n' "$PUBLIC_IP" > "$DUCKDNS_ADDRESS"
  info "$(duckdns_name).duckdns.org points at $PUBLIC_IP"
}

# What the timer runs. An outage is not a failure of the unit: the next run tries again.
duckdns_run() {
  [[ -f "$INSTALL_ENV" ]] || return 0
  load_install_env
  normalise_edge
  refresh_duckdns || [[ $? == 2 ]]
}

# Nothing echoes, and a paste that did not land looks like one that did, so it says what was read.
read_duckdns_token() {
  read -rsp "    DuckDNS token: " DUCKDNS_TOKEN < "$1"
  printf '\n'
  DUCKDNS_TOKEN="${DUCKDNS_TOKEN//[[:space:]]/}"
  [[ -z "$DUCKDNS_TOKEN" ]] || info "read a ${#DUCKDNS_TOKEN}-character token"
}

# Sets the records where it can, and otherwise prints the ones to create by hand.
# Never fails: the caller waits for DNS afterwards either way. $1 is what to say about
# keeping the token, or empty when this run keeps none.
setup_dns() {
  local name source status
  name=$(duckdns_name)
  source=$(ask_source)

  if dns_ready; then
    info "DNS already points at $PUBLIC_IP"
    if [[ -n "$name" && -n "${1:-}" && -n "$source" && -z "${DUCKDNS_TOKEN:-}" ]]; then
      printf '\n'
      info "If the public address of this server can change, paste your DuckDNS token (shown at the top"
      info "of duckdns.org once signed in). Otherwise press Enter."
      info "$1"
      read_duckdns_token "$source"
    fi
    return 0
  fi

  # A token that turns out to be wrong is worth another go rather than an abort: it
  # is the one thing here the user can fix in a few seconds.
  while [[ -n "$name" ]]; do
    if [[ -z "${DUCKDNS_TOKEN:-}" ]]; then
      [[ -n "$source" ]] || break
      printf '\n'
      info "Paste your DuckDNS token (shown at the top of duckdns.org once signed in) and the DNS"
      info "record for $name.duckdns.org is set for you. Otherwise press Enter to set it yourself."
      [[ -z "${1:-}" ]] || info "$1"
      read_duckdns_token "$source"
      [[ -n "$DUCKDNS_TOKEN" ]] || break
    fi
    log "DNS record at DuckDNS"
    status=0
    duckdns_records || status=$?
    (( status != 0 )) || return 0
    # DuckDNS did not judge the token, so it stays for the timer to try.
    (( status != 2 )) || break
    DUCKDNS_TOKEN=
    [[ -n "$source" ]] || break
  done

  printf '\n'
  if [[ -n "$name" ]]; then
    info "At duckdns.org, set the current ip of $name to $PUBLIC_IP now."
  else
    info "Create these two DNS records at your domain provider now:"
    printf '\n      %-28s A   %s\n      %-28s A   %s\n\n' "$BASE_DOMAIN" "$PUBLIC_IP" "*.$BASE_DOMAIN" "$PUBLIC_IP"
    info "Do not proxy them through Cloudflare."
  fi
  info "Nocturne waits until $BASE_DOMAIN and *.$BASE_DOMAIN resolve before requesting certificates."
}

# ── Settings kept on the server

install_env() {
  printf 'BASE_DOMAIN=%s\nPUBLIC_IP=%s\nNOCTURNE_VERSION=%s\nEDGE=%s\nPROXY_BIND=%s\nPROXY_PORT=%s\nDUCKDNS_TOKEN=%s\n' \
    "$BASE_DOMAIN" "${PUBLIC_IP:-}" "$NOCTURNE_VERSION" "$EDGE" "$PROXY_BIND" "$PROXY_PORT" "${DUCKDNS_TOKEN:-}"
}

# Read as text, never run as shell. With "unset", a value the caller set wins
# over the remembered one.
load_install_env() {
  [[ -f "$INSTALL_ENV" ]] || return 0
  local only_unset="${1:-}" line key
  while IFS= read -r line; do
    key=${line%%=*}
    [[ "$key" =~ ^[A-Z_][A-Z0-9_]*$ ]] || continue
    [[ -n "$only_unset" && -n "${!key:-}" ]] || printf -v "$key" '%s' "${line#*=}"
  done < "$INSTALL_ENV"
}

# Keeps the settings another installer wrote there, e.g. Oracle Cloud's.
save_install_env() {
  local kept=""
  [[ -f "$INSTALL_ENV" ]] && kept=$(grep -vE '^(BASE_DOMAIN|PUBLIC_IP|NOCTURNE_VERSION|EDGE|PROXY_BIND|PROXY_PORT|DUCKDNS_TOKEN)=' "$INSTALL_ENV" || true)
  rm -f "$INSTALL_ENV.new"
  (umask 077; { install_env; [[ -z "$kept" ]] || printf '%s\n' "$kept"; } > "$INSTALL_ENV.new")
  mv "$INSTALL_ENV.new" "$INSTALL_ENV"
}

# Puts back the install.env a run saved over, from the copy it kept beside it: an empty copy
# says the run made the first, so none is put back and no boot should try to converge. Without
# a copy the refused settings are the ones a converge passed before, and they stay.
restore_install_env() {
  local earlier="$INSTALL_ENV.earlier"
  [[ -e "$earlier" ]] || return 0
  if [[ -s "$earlier" ]]; then
    mv "$earlier" "$INSTALL_ENV"
  else
    rm -f "$INSTALL_ENV" "$earlier"
    systemctl disable nocturne.service >/dev/null 2>&1 || true
  fi
}

# Only this script ends a run with DNS_PENDING or SETTINGS_REFUSED, by exit. Any other failure
# ends it with 1, since a stray 3 or 4 from a command would be read as one of them.
reserve_exit_statuses() {
  set -E
  trap 'exit 1' ERR
}

restore_when_refused() {
  [[ "$1" != "$SETTINGS_REFUSED" ]] || restore_install_env
}

# No Requires=docker.service: docker.service does not exist until this script
# installs it, and an unsatisfiable Requires leaves the unit silently inactive
# rather than failing. After= is ignored when the unit is absent, so ordering
# still applies once Docker is there.
unit_file() {
  cat <<UNIT_EOF
[Unit]
Description=Nocturne
After=docker.service network-online.target
Wants=network-online.target

[Service]
Type=oneshot
RemainAfterExit=yes
TimeoutStartSec=infinity
ExecStart=$SELF_PATH --converge

[Install]
WantedBy=multi-user.target
UNIT_EOF
}

duckdns_unit_file() {
  cat <<UNIT_EOF
[Unit]
Description=Move the DuckDNS record of Nocturne to this server's public address
After=network-online.target
Wants=network-online.target

[Service]
Type=oneshot
ExecStart=$SELF_PATH --duckdns
UNIT_EOF
}

# Starts and stops with nocturne.service, so a server whose unit is disabled leaves the record alone.
duckdns_timer_file() {
  cat <<UNIT_EOF
[Unit]
Description=Keep the DuckDNS record of Nocturne current
PartOf=nocturne.service

[Timer]
OnCalendar=*:0/5
RandomizedDelaySec=60

[Install]
WantedBy=nocturne.service
UNIT_EOF
}

ensure_duckdns_timer() {
  if [[ -n "${DUCKDNS_TOKEN:-}" ]]; then
    duckdns_unit_file > "$DUCKDNS_UNIT_PATH"
    duckdns_timer_file > "$DUCKDNS_TIMER_PATH"
    systemctl daemon-reload
    systemctl enable --now nocturne-duckdns.timer >/dev/null 2>&1 \
      || warn "could not start nocturne-duckdns.timer, so the DuckDNS record is not kept current."
  elif [[ -f "$DUCKDNS_TIMER_PATH" ]]; then
    systemctl disable --now nocturne-duckdns.timer >/dev/null 2>&1 || true
    rm -f "$DUCKDNS_UNIT_PATH" "$DUCKDNS_TIMER_PATH"
    systemctl daemon-reload
  fi
}

# The settings this script remembers that the script $1 does not remember, and so would ignore.
# A name used only as a constant or in a message does not count.
settings_unknown_to() {
  local key
  while IFS= read -r key; do
    grep -qF -- "$key=%s" "$1" || printf ' %s' "$key"
  done < <(install_env | cut -d= -f1)
}

# Keeps the installer of the release being installed, so the secrets and the bundle it
# converges on belong together. One without it, or that does not know a setting this run
# saves (v0.4.0's has no EDGE), gives way to this copy. Renames into place: bash reads a
# running script by offset, so one rewritten underneath it resumes mid-line.
install_self() {
  local unknown="" release=""
  if curl -fsSL -o "$SELF_PATH.new" "$RELEASES/download/$NOCTURNE_VERSION/install.sh" 2>/dev/null \
     && bash -n "$SELF_PATH.new" 2>/dev/null; then
    unknown=$(settings_unknown_to "$SELF_PATH.new")
    [[ -n "$unknown" ]] || release=1
  fi
  if [[ -n "$release" ]]; then
    chmod 755 "$SELF_PATH.new"
    mv "$SELF_PATH.new" "$SELF_PATH"
  else
    rm -f "$SELF_PATH.new"
    if [[ -n "$SCRIPT_FILE" && -f "$SCRIPT_FILE" ]]; then
      if [[ "$(readlink -f "$SCRIPT_FILE")" != "$SELF_PATH" ]]; then
        install -m 755 "$SCRIPT_FILE" "$SELF_PATH.new"
        mv "$SELF_PATH.new" "$SELF_PATH"
      fi
    elif [[ ! -x "$SELF_PATH" || -n "$(settings_unknown_to "$SELF_PATH")" ]]; then
      [[ -z "$unknown" ]] \
        || die "the install.sh of $NOCTURNE_VERSION does not know$unknown. Save this script to a file and run that, or set NOCTURNE_VERSION to a newer release"
      die "could not download install.sh for $NOCTURNE_VERSION to keep on this server"
    fi
  fi
  unit_file > "$UNIT_PATH"
  systemctl daemon-reload
  systemctl enable nocturne.service >/dev/null 2>&1
}

# ── The server's state

# None for a proxy: Docker publishes the proxy port past the firewall anyway, so PROXY_BIND limits it.
CADDY_PORTS=(80/tcp 443/tcp 443/udp)
IPTABLES_RULES=/etc/iptables/rules.v4

edge_ports() {
  [[ "$EDGE" == proxy ]] || printf '%s\n' "${CADDY_PORTS[@]}"
}

ufw_active() { command -v ufw >/dev/null 2>&1 && grep -q '^Status: active' < <(ufw status 2>/dev/null); }

iptables_rule() {
  if [[ "$2" == tcp ]]; then
    printf '%s' "-A INPUT -p tcp -m state --state NEW -m tcp --dport $1 -j ACCEPT"
  else
    printf '%s' "-A INPUT -p udp -m udp --dport $1 -j ACCEPT"
  fi
}

# Names the rules for Caddy's ports that ensure_firewall left open. Not closed here: a proxy
# on this server needs the same ports.
caddy_ports_notice() {
  local port proto ufw_open=() rules_open=() allowed=""
  ufw_active && allowed=$(ufw status 2>/dev/null | awk '$2 ~ /^ALLOW/ {print $1}')
  for port in "${CADDY_PORTS[@]}"; do
    proto=${port#*/}
    if grep -qx -- "$port" <<< "$allowed"; then
      ufw_open+=("$port")
    fi
    if [[ -f "$IPTABLES_RULES" ]] && grep -qxF -- "$(iptables_rule "${port%/*}" "$proto")" "$IPTABLES_RULES"; then
      rules_open+=("$(iptables_rule "${port%/*}" "$proto")")
    fi
  done
  if (( ${#ufw_open[@]} )); then
    info "ufw still allows the ports Caddy used. If nothing on this server needs them, close them:"
    for port in "${ufw_open[@]}"; do
      info "  ufw delete allow $port"
    done
  fi
  if (( ${#rules_open[@]} )); then
    info "$IPTABLES_RULES still accepts the ports Caddy used. If nothing on this server needs them,"
    info "remove these lines from it, then run: netfilter-persistent reload"
    for port in "${rules_open[@]}"; do
      info "  $port"
    done
  fi
}

ensure_firewall() {
  # Oracle's Ubuntu image rejects inbound traffic other than SSH in the instance's
  # own iptables rules, independently of the VCN security list.
  local rules="$IPTABLES_RULES" changed="" rule port proto
  if [[ -f "$rules" ]] && grep -q -- '-A INPUT -j REJECT' "$rules"; then
    while IFS=/ read -r port proto; do
      rule=$(iptables_rule "$port" "$proto")
      if ! grep -qF -- "$rule" "$rules"; then
        sed -i "/-A INPUT -j REJECT/i $rule" "$rules"
        changed=1
      fi
    done < <(edge_ports)
    if [[ -n "$changed" ]]; then
      netfilter-persistent reload
      info "opened ports $(edge_ports | cut -d/ -f1 | sort -un | paste -sd ' ')"
    fi
  fi

  if ufw_active; then
    while IFS= read -r port; do
      ufw allow "$port" >/dev/null
    done < <(edge_ports)
  fi
}

# A new cloud server can be without a route to the internet for its first
# minutes. Retry rather than fail, so a boot-time run heals itself.
ensure_docker() {
  if command -v docker >/dev/null 2>&1; then
    systemctl enable --now docker >/dev/null 2>&1 || true
    return 0
  fi
  local try script
  script=$(mktemp)
  for try in $(seq 1 20); do
    if curl -fsSL -o "$script" https://get.docker.com && sh "$script"; then
      rm -f "$script"
      systemctl enable --now docker
      info "installed Docker"
      return 0
    fi
    info "could not install Docker (attempt $try); this server may have no internet access yet. Retrying in 30s"
    sleep 30
  done
  rm -f "$script"
  warn "giving up on installing Docker. Check that this server can reach the internet. If it can, get.docker.com may not support this system: install Docker yourself and run this again."
  return 1
}

ensure_compose() {
  local have
  have=$(docker compose version --short 2>/dev/null) \
    || die "Docker is installed without its Compose plugin. Install the docker-compose-plugin package (docker-compose-v2 on Ubuntu's own Docker) and run this again."
  have=${have#v}
  [[ "$(printf '%s\n%s\n' "$MIN_COMPOSE" "$have" | sort -V | head -n 1)" == "$MIN_COMPOSE" ]] \
    || die "Docker Compose $have is too old; Nocturne needs $MIN_COMPOSE or newer. Update Docker and run this again."
}

# Downloads each file next to its final name, so a failure leaves the bundle as it was.
download_files() {
  local base="$1" file
  shift
  for file; do
    curl -fsSL -o "$file.new" "$base/$file" || return 1
  done
}

# An older release's override publishes the proxy port on every address, past the proxy, and
# only on the default port. Checked before the bundle or .env changes, and a refusal ends the
# run with SETTINGS_REFUSED, so run_install puts back the settings it saved.
require_proxy_settings() {
  [[ "$EDGE" == proxy ]] || return 0
  grep -q NOCTURNE_PROXY_BIND "$1" \
    || fail "$SETTINGS_REFUSED" "the $NOCTURNE_VERSION bundle cannot keep port $PROXY_PORT to PROXY_BIND. Use EDGE=proxy with a newer release."
  [[ "$PROXY_PORT" == "$DEFAULT_PROXY_PORT" ]] || grep -q NOCTURNE_PROXY_PORT "$1" \
    || fail "$SETTINGS_REFUSED" "the $NOCTURNE_VERSION bundle cannot publish port $PROXY_PORT. Use the default PROXY_PORT of $DEFAULT_PROXY_PORT, or a newer release."
}

ensure_bundle() {
  local want="$NOCTURNE_VERSION" have="" try file missing="" files refused
  mapfile -t files < <(compose_files)
  files+=(default.env.example)
  [[ -f .bundle-version ]] && have=$(cat .bundle-version)
  for file in "${files[@]}"; do
    [[ -f "$file" ]] || missing=1
  done
  if [[ -z "$missing" && "$have" == "$want" ]]; then
    require_proxy_settings docker-compose.byo-proxy.yaml
    return 0
  fi
  info "downloading Nocturne $want"
  for try in $(seq 1 20); do
    if download_files "$RELEASES/download/$want" "${files[@]}"; then
      refused=0
      (require_proxy_settings docker-compose.byo-proxy.yaml.new) || refused=$?
      if (( refused )); then
        for file in "${files[@]}"; do
          rm -f "$file.new"
        done
        exit "$refused"
      fi
      for file in "${files[@]}"; do
        mv "$file.new" "$file"
      done
      # Kept until the images are pulled, so a pull that fails is retried by the next run.
      : > .pull-pending
      printf '%s\n' "$want" > .bundle-version
      return 0
    fi
    info "download failed (attempt $try); retrying in 30s"
    sleep 30
  done
  for file in "${files[@]}"; do
    rm -f "$file.new"
  done
  warn "could not download the Nocturne $want release bundle"
  return 1
}

# The value goes in through the environment, which only root can read: as an argument, a
# generated secret would show in ps.
set_env() {
  local tmp
  tmp=$(mktemp .env.XXXXXX)
  NOCTURNE_ENV_KEY="$1=" NOCTURNE_ENV_VALUE="$2" awk '
    index($0, ENVIRON["NOCTURNE_ENV_KEY"]) == 1 { print ENVIRON["NOCTURNE_ENV_KEY"] ENVIRON["NOCTURNE_ENV_VALUE"]; next }
    { print }' .env > "$tmp" || { rm -f "$tmp"; return 1; }
  mv "$tmp" .env
}
get_env() { sed -n "s|^$1=||p" .env; }

ensure_env() {
  if [[ ! -f .env ]]; then
    # A hand install in another directory called nocturne owns these volumes (Compose names a
    # project after its directory), and its database keeps the passwords it started with.
    if [[ -n "$(docker volume ls -q --filter label=com.docker.compose.project=nocturne 2>/dev/null)" ]]; then
      die "Docker already holds the data of a Nocturne installation, and $INSTALL_DIR/.env does not exist. New passwords would lock Nocturne out of that database. Copy the .env of that installation to $INSTALL_DIR/.env and run this again."
    fi
    install -m 600 default.env.example .env
    info "created .env"
  fi

  # Settings the release added since this .env was written, so an upgrade does
  # not leave the stack missing values it now expects.
  local line key
  while IFS= read -r line; do
    key=${line%%=*}
    if ! grep -q "^${key}=" .env; then
      printf '%s\n' "$line" >> .env
      info "added new setting $key"
    fi
  done < <(grep -E '^[A-Za-z_][A-Za-z0-9_]*=' default.env.example)
  # Compose drops the carriage return of a line saved on Windows, so `KEY=\r` is empty to it.
  # Unstripped, the check for a blank below reads the \r as a value and generates nothing.
  sed -i 's/\r$//' .env

  set_env BASE_DOMAIN "$BASE_DOMAIN"
  # Another installer names itself here, e.g. Proxmox's.
  [[ -z "${NOCTURNE_INSTALL_TYPE:-}" ]] || set_env NOCTURNE_INSTALL_TYPE "$NOCTURNE_INSTALL_TYPE"
  # Compose reads COMPOSE_FILE from .env, so a bare docker compose here runs this edge.
  grep -q '^COMPOSE_FILE=' .env || printf 'COMPOSE_FILE=\n' >> .env
  set_env COMPOSE_FILE "$(compose_files | paste -sd :)"
  if [[ "$EDGE" == proxy ]]; then
    grep -q '^NOCTURNE_PROXY_BIND=' .env || printf 'NOCTURNE_PROXY_BIND=\n' >> .env
    # Docker publishes on 0.0.0.0 for IPv4 only. Empty publishes on every address, IPv6 too.
    if [[ "$PROXY_BIND" == 0.0.0.0 ]]; then
      set_env NOCTURNE_PROXY_BIND ""
    else
      set_env NOCTURNE_PROXY_BIND "$PROXY_BIND"
    fi
    grep -q '^NOCTURNE_PROXY_PORT=' .env || printf 'NOCTURNE_PROXY_PORT=\n' >> .env
    set_env NOCTURNE_PROXY_PORT "$PROXY_PORT"
  fi

  # Only fill in a blank: Postgres keeps the password it was initialised with.
  for key in "${GENERATED_SECRETS[@]}"; do
    grep -q "^${key}=" .env || printf '%s=\n' "$key" >> .env
    if [[ -z "$(get_env "$key")" ]]; then
      set_env "$key" "$(openssl rand -hex 24)"
      info "generated $key"
    fi
  done
  chmod 600 .env

  for key in BASE_DOMAIN "${GENERATED_SECRETS[@]}"; do
    [[ -n "$(get_env "$key")" ]] || { warn "$key is empty in .env and could not be filled in"; return 1; }
  done
}

wait_for_dns() {
  # Unset waits for ever, as the boot-time run wants: up whenever the records appear.
  local deadline=""
  [[ -n "${NOCTURNE_DNS_TIMEOUT:-}" ]] && deadline=$((SECONDS + NOCTURNE_DNS_TIMEOUT))
  # The address remembered at install time can be out of date after a boot.
  refresh_duckdns || true
  while ! dns_ready; do
    if [[ -n "$deadline" ]] && (( SECONDS >= deadline )); then
      info "$BASE_DOMAIN and *.$BASE_DOMAIN still do not point at $PUBLIC_IP"
      return 1
    fi
    info "waiting for DNS: $BASE_DOMAIN and *.$BASE_DOMAIN must point at $PUBLIC_IP"
    sleep 30
    refresh_duckdns || true
  done
}

# Brings this server to the state described by install.env. Safe to run at any
# time, as often as you like.
converge() {
  reserve_exit_statuses

  # Serialise against the boot-time run of this same script, and read the settings once it is done:
  # a run can save new ones, or take its refused ones away, during the wait.
  exec 9>"$LOCK_FILE"
  flock -w 600 9 || die "another nocturne-up is already running"
  [[ -f "$INSTALL_ENV" ]] || die "$INSTALL_ENV does not exist. Run this script without --converge first."
  cd "$INSTALL_DIR"
  load_install_env
  normalise_edge

  ensure_firewall
  ensure_docker
  ensure_compose
  trap 'restore_when_refused $?' EXIT
  ensure_bundle
  trap - EXIT
  rm -f "$INSTALL_ENV.earlier"
  ensure_duckdns_timer
  ensure_env
  [[ "$EDGE" == proxy ]] || wait_for_dns || exit "$DNS_PENDING"

  info "starting"
  if [[ -f .pull-pending ]]; then
    if docker compose pull --quiet; then
      rm -f .pull-pending
    else
      warn "could not pull every image of the new bundle, so Nocturne can start on older images. Run this script again, or restart the server, to pull them again."
    fi
  fi
  docker compose up -d
  # The override parks Caddy rather than removing it, so one started under the caddy edge
  # would keep ports 80 and 443.
  if [[ "$EDGE" == proxy ]]; then
    docker compose rm --stop --force caddy >/dev/null 2>&1 || true
  fi

  # What another installer adds to this one. Left until last: Nocturne itself
  # matters more than anything that rides along with it.
  local hook
  for hook in "$INSTALL_DIR"/post-up.d/*; do
    if [[ -x "$hook" ]]; then
      "$hook" || warn "$hook failed"
    fi
  done

  info "up to date"
}

# ── Install

require_server() {
  [[ $EUID -eq 0 ]] || die "run this as root: sudo bash install.sh"
  local tool missing=()
  for tool in curl openssl flock getent systemctl; do
    command -v "$tool" >/dev/null 2>&1 || missing+=("$tool")
  done
  [[ ${#missing[@]} -eq 0 ]] || die "this server lacks: ${missing[*]}. Install them and run this again."
}

run_install() {
  reserve_exit_statuses
  require_server
  require_dns_wait
  require_public_ip
  normalise_version
  mkdir -p "$INSTALL_DIR"
  # The converge reads the token from install.env; no other child needs it.
  export -n DUCKDNS_TOKEN

  local requested_version="${NOCTURNE_VERSION:-}" requested_ip="${PUBLIC_IP:-}" source
  load_install_env unset
  source=$(ask_source)

  if [[ -z "${BASE_DOMAIN:-}" ]]; then
    [[ -n "$source" ]] || die "set BASE_DOMAIN to the domain Nocturne should answer on"
    read -rp "Domain Nocturne should answer on (e.g. nocturne.example.com): " BASE_DOMAIN < "$source"
  fi
  normalise_domain
  normalise_edge

  # A run by hand moves to the latest release; only the boot-time run stays put.
  NOCTURNE_VERSION="$requested_version"
  resolve_version

  # A home connection changes its address, so the remembered one is only the
  # fallback for a run that cannot find it again.
  local detected
  if [[ "$EDGE" == proxy ]]; then
    log "Nocturne $NOCTURNE_VERSION on $BASE_DOMAIN, behind your reverse proxy"
    DUCKDNS_TOKEN=
    if [[ -f "$INSTALL_ENV" ]] && ! grep -qx EDGE=proxy "$INSTALL_ENV"; then
      caddy_ports_notice
    fi
  else
    if [[ -z "$requested_ip" ]]; then
      if detected=$(detect_public_ip); then
        PUBLIC_IP="$detected"
      fi
      [[ -n "${PUBLIC_IP:-}" ]] || die "could not find this server's public IP address; set PUBLIC_IP"
    fi

    log "Nocturne $NOCTURNE_VERSION on $BASE_DOMAIN, at $PUBLIC_IP"

    log "DNS"
    if [[ -n "$requested_ip" ]]; then
      setup_dns
    else
      setup_dns "The server keeps the token, for root only, to move the record when its address changes."
    fi
    settle_duckdns_token "$requested_ip"
  fi

  log "Setup scripts"
  systemctl stop nocturne.service >/dev/null 2>&1 || true
  # --no-block, because the unit's own run has no DNS deadline: a blocking start
  # could sit here for ever. On exit, so an interrupted run leaves it waiting too.
  # Without install.env the unit's converge would only fail on the missing file.
  trap '[[ ! -f "$INSTALL_ENV" ]] || systemctl start --no-block nocturne.service >/dev/null 2>&1 || true' EXIT
  # Saved once the script that reads them is in place: the trap starts the unit with it.
  install_self
  # Kept until a converge passes the bundle check, so a run that failed before it leaves the
  # settings from before the first of them to come back.
  local earlier="$INSTALL_ENV.earlier"
  if [[ ! -f "$INSTALL_ENV" ]]; then
    : > "$earlier"
  elif [[ ! -e "$earlier" ]]; then
    cp -p "$INSTALL_ENV" "$earlier.new"
    # An empty copy means there was none, which a rename that reaches the disk before its data would leave.
    sync -f "$earlier.new"
    mv "$earlier.new" "$earlier"
  fi
  save_install_env
  # The next refresh sets the record again, which repairs one changed elsewhere.
  rm -f "$DUCKDNS_ADDRESS"
  info "installed $SELF_PATH and the nocturne systemd unit"

  log "Configuring the server"
  info "Docker, the Nocturne $NOCTURNE_VERSION bundle, secrets, then the stack. Safe to repeat."
  # The summary shows the instance key, which a stopped run made already.
  local status=0
  NOCTURNE_DNS_TIMEOUT=$(( ${DNS_WAIT_MINUTES:-10} * 60 )) "$SELF_PATH" --converge || status=$?
  case "$status" in
    0)
      if wait_for_nocturne; then
        summary Done
      else
        summary "Installed, not answering yet"
      fi
      ;;
    "$SETTINGS_REFUSED")
      info "install.env is as it was before this run. The settings this run was given are not kept."
      return 1
      ;;
    "$DNS_PENDING")
      summary "Waiting for DNS"
      printf '\n'
      info "The server carries on by itself: it starts Nocturne once $BASE_DOMAIN and *.$BASE_DOMAIN"
      info "point at $PUBLIC_IP. Follow it with: sudo journalctl -fu nocturne"
      exit "$DNS_PENDING"
      ;;
    *)
      summary "Not finished"
      printf '\n'
      info "The server did not finish configuring itself. Nothing is lost: fix what it reported"
      info "and run this script again, which resumes from wherever it stopped."
      return 1
      ;;
  esac
}

# A new instance answers 503 setup_required until its first account exists, which counts as up.
nocturne_answers() {
  local reply
  reply=$(curl -sS --max-time 10 -w '\n%{http_code}' "$@" 2>/dev/null) || return 1
  case "${reply##*$'\n'}" in
    200) return 0 ;;
    503) [[ "$reply" == *'"setupRequired":true'* ]] ;;
    *) return 1 ;;
  esac
}

wait_for_nocturne() {
  if [[ "$EDGE" == proxy ]]; then
    wait_for_gateway
    return
  fi
  log "Waiting for https://$BASE_DOMAIN"
  info "Certificates are issued on the first request, which takes a minute or so."
  local deadline=$((SECONDS + 10 * 60))
  # Asked of this server directly: a home router often cannot reach its own public address.
  until nocturne_answers --resolve "$BASE_DOMAIN:443:127.0.0.1" "https://$BASE_DOMAIN/api/v1/status.json"; do
    if (( SECONDS >= deadline )); then
      printf '\n'
      info "Not answering yet. That is expected if the DNS records are new, or if ports 80 and 443"
      info "do not reach this server from the internet. Check again with:"
      info "  curl https://$BASE_DOMAIN/api/v1/status.json"
      info "or re-run this script, which is safe and repairs anything that did not finish."
      return 1
    fi
    sleep 15
  done
}

# Asked the way a proxy asks: the gateway reconstructs the browser's origin from these headers.
wait_for_gateway() {
  log "Waiting for the gateway on port $PROXY_PORT"
  local deadline=$((SECONDS + 5 * 60))
  until nocturne_answers -H "Host: $BASE_DOMAIN" -H "X-Forwarded-Host: $BASE_DOMAIN" -H "X-Forwarded-Proto: https" \
      "http://$(gateway_host):$PROXY_PORT/api/v1/status.json"; do
    if (( SECONDS >= deadline )); then
      printf '\n'
      info "Not answering yet. See what the stack reported with:"
      info "  cd $INSTALL_DIR && sudo docker compose logs"
      info "or re-run this script, which is safe and repairs anything that did not finish."
      return 1
    fi
    sleep 10
  done
}

proxy_instructions() {
  local address="$PROXY_BIND"
  [[ "$address" != 0.0.0.0 ]] || address=$(lan_ip)
  info "Point your reverse proxy at http://${address:-<this server>}:$PROXY_PORT for all three of:"
  printf '\n      %s\n      %s\n      %s\n\n' "$BASE_DOMAIN" "*.$BASE_DOMAIN" "*.share.$BASE_DOMAIN"
  info "It must keep the Host header and set X-Forwarded-Proto and X-Forwarded-Host."
  info "Worked nginx, Traefik and Caddy configurations:"
  info "  @@DOCS@@/installation/reverse-proxy"
  if [[ "$PROXY_BIND" == 127.0.0.1 ]]; then
    info "Port $PROXY_PORT listens on this server only. For a proxy on another machine, run this"
    info "again with PROXY_BIND set to this server's LAN address."
  else
    info "Port $PROXY_PORT skips your proxy. Do not forward it from the internet."
  fi
}

summary() {
  local instance_key=""
  [[ -f "$INSTALL_DIR/.env" ]] && instance_key=$(sed -n 's/^INSTANCE_KEY=//p' "$INSTALL_DIR/.env")

  log "$1"
  if [[ "$EDGE" == proxy ]]; then
    proxy_instructions
  fi
  [[ "$1" != Done ]] || info "Open https://$BASE_DOMAIN to create your first site and passkey."
  info "Files: $INSTALL_DIR. Database passwords are in .env; Nocturne generated them and only it needs them."
  info "Back up .env apart from your database backups. If you lose DATA_PROTECTION_KEY, Nocturne does"
  info "not start until you set the original value again. The install docs list the last-resort reset."
  info "Logs:  sudo journalctl -u nocturne   and   cd $INSTALL_DIR && sudo docker compose logs"
  info "Fix:   sudo $SELF_PATH   It is this script, kept on the server."
  printf '\n'
  if [[ -n "$instance_key" ]]; then
    info "Your instance key. It is the master credential for this installation, used for administrative"
    info "API access and account recovery. Save it in a password manager now; it is shown again on re-runs."
    printf '\n      %s\n' "$instance_key"
  else
    info "The instance key does not exist yet. Run this script again later to see it."
  fi
}

if [[ -z "${NOCTURNE_INSTALL_LIB:-}" ]]; then
  # systemd sets INVOCATION_ID. A unit from before --converge existed passes no
  # argument, and an install run from inside the unit would stop that unit.
  MODE="${1:-}"
  [[ -n "$MODE" || -z "${INVOCATION_ID:-}" || ! -f "$INSTALL_ENV" ]] || MODE=--converge
  case "$MODE" in
    --converge) converge ;;
    --duckdns) duckdns_run ;;
    "") run_install ;;
    *) die "unknown option $1" ;;
  esac
fi
