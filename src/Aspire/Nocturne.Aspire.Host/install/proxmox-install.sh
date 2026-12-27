#!/usr/bin/env bash
# Nocturne on Proxmox VE. Run as root in the shell of a Proxmox VE node:
#
#   bash -c "$(curl -fsSL @@SOURCE_REPOSITORY@@/releases/latest/download/proxmox-install.sh)"
#
# Creates an unprivileged Debian 12 container that can run Docker, then runs install.sh,
# the installer for any Linux server, inside it: Docker, the Nocturne release bundle,
# secrets and the running stack. This script holds that one whole and adds only what
# is Proxmox's.
#
# Re-running is the answer to any failure, and the way to update. The container carries
# the tag "nocturne"; a run that finds it starts it when it is stopped and runs the
# installer in it again, which keeps the keys, passwords and data it already has. A
# container without the tag is never touched.
#
# Optional environment. Each is asked for when unset and run interactively; unattended
# (NOCTURNE_NO_PROMPT=1, or no terminal at all), the defaults apply and only BASE_DOMAIN
# is required:
#   NOCTURNE_NO_PROMPT 1: ask nothing, even with a terminal
#   BASE_DOMAIN        the domain Nocturne answers on
#   EDGE               caddy: the bundled HTTPS, with ports 80 and 443 forwarded to the container
#                      proxy: your own reverse proxy forwards to the proxy port (PROXY_PORT) of the container
#   DUCKDNS_TOKEN      DuckDNS account token, for a BASE_DOMAIN under duckdns.org with EDGE=caddy
#   PROXY_BIND         with EDGE=proxy, the address the proxy port listens on in the container
#                      (default 0.0.0.0: the proxy is on another machine of your network)
#   PROXY_PORT         with EDGE=proxy, the port your reverse proxy forwards to in the container
#                      (remembered; default @@PROXY_PORT@@)
#   CTID               container ID (default: the next free one; an existing ID must carry the tag)
#   CT_HOSTNAME        container hostname (default nocturne)
#   CT_CORES           CPU cores (default 2)
#   CT_RAM_MB          memory in MiB (default 4096, at least 2048)
#   CT_SWAP_MB         swap in MiB (default 512)
#   CT_DISK_GB         root disk in GiB (default 20, at least 10)
#   CT_STORAGE         storage for the root disk (default: local-lvm, else the first that holds containers)
#   TEMPLATE_STORAGE   storage for the Debian 12 template (default: local, else the first that holds templates)
#   CT_BRIDGE          network bridge (default vmbr0)
#   CT_VLAN            VLAN tag (default: none)
#   CT_IP              dhcp, or a static address with its prefix, e.g. 192.168.1.50/24 (default dhcp)
#   CT_GATEWAY         gateway for a static address
#   NOCTURNE_VERSION   release to install (default: latest)
#   DNS_WAIT_MINUTES   how long the installer waits for your DNS records (default 10)

set -euo pipefail

TAG=nocturne
MIN_PVE=8.1
MIN_RAM_MB=2048
MIN_DISK_GB=10
# The Debian of a new container: the one a full install on a Proxmox VE node has passed on.
DEBIAN=12
DOCKER_HELP=@@DOCS@@/installation/proxmox#docker-does-not-start-in-the-container
INSTALLER_IN_CT=/root/nocturne-install.sh
INSTALLER_ENV_IN_CT=/root/nocturne-install.env

WORK=$(mktemp -d)
# The container whose /root holds the settings file, DuckDNS token included, until the installer reads it.
SETTINGS_IN=""
clean_up() {
  rm -rf "$WORK"
  [[ -z "$SETTINGS_IN" ]] || pct exec "$SETTINGS_IN" -- rm -f "$INSTALLER_ENV_IN_CT" >/dev/null 2>&1 || true
}
trap clean_up EXIT

# install.sh, as released. In the container it is the installer; here it is also the
# library this script takes its messages, its prompts and its domain checks from.
cat > "$WORK/install.sh" <<'NOCTURNE_EMBED_EOF'
#@embed install.sh
NOCTURNE_EMBED_EOF
# shellcheck disable=SC1091
NOCTURNE_INSTALL_LIB=1 . "$WORK/install.sh"

# The library's normalise_edge fills PROXY_BIND in with its own default, so what the caller
# asked for is kept apart. A new container listens on every address: it sits on the LAN, and
# the proxy that forwards to it runs on another machine.
REQUESTED_PROXY_BIND="${PROXY_BIND:-}"
NEW_CONTAINER_PROXY_BIND=0.0.0.0
INSTALL_PROXY_BIND=""
# Unset stays unset, so the installer keeps the port it remembers.
REQUESTED_PROXY_PORT="${PROXY_PORT:-}"

# ── Asking ───────────────────────────────────────────────────────────────────
# whiptail is part of every Proxmox VE install. Without a terminal nothing is
# asked and the defaults stand. Each question leaves its answer in ANSWER rather
# than printing it: a command substitution runs without errexit, so a cancel
# inside one would not stop the run.

SOURCE=$(ask_source)
command -v whiptail >/dev/null 2>&1 || SOURCE=""
BACKTITLE="Nocturne on Proxmox VE"
ANSWER=""

ask_text() {
  local title="$1" prompt="$2" default="${3:-}"
  ANSWER=$(whiptail --backtitle "$BACKTITLE" --title "$title" --inputbox "$prompt" 14 76 "$default" \
    3>&1 1>&2 2>&3 < "$SOURCE") || cancelled
  ANSWER="${ANSWER//[[:space:]]/}"
}

ask_secret() {
  local title="$1" prompt="$2"
  ANSWER=$(whiptail --backtitle "$BACKTITLE" --title "$title" --passwordbox "$prompt" 14 76 \
    3>&1 1>&2 2>&3 < "$SOURCE") || cancelled
  ANSWER="${ANSWER//[[:space:]]/}"
}

ask_yes() {
  whiptail --backtitle "$BACKTITLE" --title "$1" --yesno "$2" 16 76 < "$SOURCE"
}

# The arguments after the prompt are tag and description pairs; ANSWER is the chosen tag.
ask_menu() {
  local title="$1" prompt="$2" count
  shift 2
  count=$(( $# / 2 ))
  ANSWER=$(whiptail --backtitle "$BACKTITLE" --title "$title" --menu "$prompt" 16 78 "$count" "$@" \
    3>&1 1>&2 2>&3 < "$SOURCE") || cancelled
}

say() {
  whiptail --backtitle "$BACKTITLE" --title "$1" --msgbox "$2" 14 76 < "$SOURCE"
}

cancelled() {
  clear
  die "cancelled. Nothing was changed. Run this again to start over."
}

# Asks until the check passes. The check gets the answer and prints why it is wrong.
ask_until() {
  local kind="$1" title="$2" prompt="$3" default="$4" check="$5" problem
  while :; do
    "ask_$kind" "$title" "$prompt" "$default"
    if problem=$("$check" "$ANSWER"); then
      return 0
    fi
    say "$title" "$problem"
    default="$ANSWER"
  done
}

# ── Checks ───────────────────────────────────────────────────────────────────
# Each prints the reason and fails when the value is wrong, so the same check
# serves a question that asks again and a setting that stops the run.

check_domain() {
  local domain="${1,,}"
  is_domain "$domain" && return 0
  printf 'Enter a domain name with at least two labels, such as nocturne.example.com. An IP address does not work: every site gets a subdomain.'
  return 1
}

check_ctid() {
  [[ "$1" =~ ^[1-9][0-9]{2,8}$ ]] || { printf 'A container ID is a number from 100 to 999999999.'; return 1; }
  if pct status "$1" >/dev/null 2>&1; then
    printf 'ID %s is in use. Choose a free ID.' "$1"
    return 1
  fi
  # The node's own list misses guests on other nodes of a cluster.
  pvesh get /cluster/nextid --vmid "$1" >/dev/null 2>&1 \
    || { printf 'ID %s is in use in this cluster. Choose a free ID.' "$1"; return 1; }
}

check_hostname() {
  [[ "$1" =~ ^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$ ]] && return 0
  printf 'A hostname has lower-case letters, digits and hyphens, and does not start or end with a hyphen.'
  return 1
}

check_cores() {
  [[ "$1" =~ ^[1-9][0-9]?$ ]] || { printf 'Enter a number of CPU cores from 1 to 99.'; return 1; }
  local have
  have=$(nproc)
  (( $1 <= have )) || { printf 'This node has %s cores. Enter %s or fewer.' "$have" "$have"; return 1; }
}

check_ram() {
  [[ "$1" =~ ^[1-9][0-9]*$ ]] && (( $1 >= MIN_RAM_MB )) && return 0
  printf 'Nocturne needs at least %s MiB of memory. Enter a number of MiB, such as 4096.' "$MIN_RAM_MB"
  return 1
}

check_swap() {
  [[ "$1" =~ ^[0-9]+$ ]] && return 0
  printf 'Enter a number of MiB, or 0 for no swap.'
  return 1
}

check_disk() {
  [[ "$1" =~ ^[1-9][0-9]*$ ]] && (( $1 >= MIN_DISK_GB )) && return 0
  printf 'Nocturne needs at least %s GiB of disk. Enter a number of GiB, such as 20.' "$MIN_DISK_GB"
  return 1
}

check_bridge() {
  [[ -n "$1" && -d "/sys/class/net/$1/bridge" ]] && return 0
  printf 'There is no bridge named "%s" on this node. Bridges here: %s' "$1" "$(bridges | paste -sd ' ')"
  return 1
}

check_vlan() {
  [[ -z "$1" || ( "$1" =~ ^[1-9][0-9]{0,3}$ && $1 -le 4094 ) ]] && return 0
  printf 'A VLAN tag is a number from 1 to 4094. Leave it empty for no VLAN.'
  return 1
}

check_ip() {
  [[ "$1" == dhcp ]] && return 0
  if [[ "$1" == */* ]] && is_ipv4 "${1%/*}" && [[ "${1#*/}" =~ ^([89]|[12][0-9]|3[0-2])$ ]]; then
    return 0
  fi
  printf 'Enter dhcp, or an address with its prefix length, such as 192.168.1.50/24.'
  return 1
}

check_gateway() {
  is_ipv4 "$1" && return 0
  printf 'Enter the IPv4 address of the gateway, such as 192.168.1.1.'
  return 1
}

check_storage() {
  local kind="$1" name="$2"
  grep -qx -- "$name" < <(storages "$kind") && return 0
  printf 'There is no active storage named "%s" that holds %s. Storages that do: %s' \
    "$name" "$(storage_noun "$kind")" "$(storages "$kind" | paste -sd ' ')"
  return 1
}
check_rootdir_storage() { check_storage rootdir "$1"; }
check_template_storage() { check_storage vztmpl "$1"; }

# Stops the run with the check's reason when an unattended setting is wrong.
require() {
  local name="$1" check="$2" problem
  problem=$("$check" "${!name}") || die "$name: $problem"
}

# The container settings and their checks, in the order they are asked.
CONTAINER_CHECKS=(
  "CTID check_ctid" "CT_HOSTNAME check_hostname" "CT_CORES check_cores" "CT_RAM_MB check_ram"
  "CT_SWAP_MB check_swap" "CT_DISK_GB check_disk" "CT_STORAGE check_rootdir_storage"
  "TEMPLATE_STORAGE check_template_storage" "CT_BRIDGE check_bridge" "CT_VLAN check_vlan"
  "CT_IP check_ip" "CT_GATEWAY check_gateway"
)

# Prints the first container setting that is wrong, with the reason; fails when all are right.
invalid_setting() {
  local entry name check problem
  for entry in "${CONTAINER_CHECKS[@]}"; do
    read -r name check <<< "$entry"
    [[ "$name" == CT_GATEWAY && "$CT_IP" == dhcp ]] && continue
    if ! problem=$("$check" "${!name}"); then
      printf '%s: %s' "$name" "$problem"
      return 0
    fi
  done
  return 1
}

require_container_settings() {
  local entry name check
  for entry in "${CONTAINER_CHECKS[@]}"; do
    read -r name check <<< "$entry"
    [[ "$name" == CT_GATEWAY && "$CT_IP" == dhcp ]] && continue
    require "$name" "$check"
  done
}

# ── The node ─────────────────────────────────────────────────────────────────

require_node() {
  [[ $EUID -eq 0 ]] || die "run this as root in the shell of a Proxmox VE node"
  local tool
  for tool in pct pveam pvesh pvesm pveversion; do
    command -v "$tool" >/dev/null 2>&1 \
      || die "this is not a Proxmox VE node ($tool is missing). Run this in the node's shell: Datacenter, then the node, then Shell."
  done
  # Proxmox publishes container templates for amd64 only.
  [[ "$(uname -m)" == x86_64 ]] || die "Proxmox VE container templates exist for x86_64 only, and this node is $(uname -m)"

  local version
  version=$(pveversion | sed -n 's|^pve-manager/\([0-9][0-9.]*\).*|\1|p')
  [[ -n "$version" ]] || die "could not read the Proxmox VE version from: $(pveversion)"
  # Docker's overlay storage in an unprivileged container needs the kernel and ZFS of 8.1.
  [[ "$(printf '%s\n%s\n' "$MIN_PVE" "$version" | sort -V | head -n 1)" == "$MIN_PVE" ]] \
    || die "Proxmox VE $version is too old; Nocturne needs $MIN_PVE or newer. Update the node and run this again."
}

bridges() {
  local dev
  for dev in /sys/class/net/*/bridge; do
    [[ -d "$dev" ]] && basename "$(dirname "$dev")"
  done
}

# Active storages of this node that hold the content type.
storages() { pvesm status -content "$1" 2>/dev/null | awk 'NR > 1 && $3 == "active" {print $1}'; }

storage_noun() { [[ "$1" == rootdir ]] && printf 'container disks' || printf 'container templates'; }

default_bridge() {
  if [[ -d /sys/class/net/vmbr0/bridge ]]; then
    printf 'vmbr0'
  else
    bridges | head -n 1
  fi
}

default_storage() {
  local kind="$1" preferred="$2"
  if grep -qx -- "$preferred" < <(storages "$kind"); then
    printf '%s' "$preferred"
  else
    storages "$kind" | head -n 1
  fi
}

# The IDs of the containers that carry the tag. pct config prints tags joined by ";".
tagged_containers() {
  local id
  for id in $(pct list | awk 'NR > 1 {print $1}'); do
    pct config "$id" 2>/dev/null | awk -v tag="$TAG" '
      $1 == "tags:" { n = split($2, t, /[;, ]/); for (i = 1; i <= n; i++) if (t[i] == tag) found = 1 }
      END { exit !found }' && printf '%s\n' "$id"
  done
}

is_tagged() { grep -qx -- "$1" < <(tagged_containers); }

# The tagged containers on the other nodes of a cluster, as "ID node" lines: pct sees only this node.
tagged_elsewhere() {
  pvesh get /cluster/resources --type vm --output-format json 2>/dev/null | perl -MJSON::PP -e '
    my ($tag, $here) = @ARGV;
    local $/;
    my $all = eval { decode_json(<STDIN>) } || [];
    for my $guest (@$all) {
      next if ($guest->{type} // "") ne "lxc" || ($guest->{node} // "") eq $here;
      print "$guest->{vmid} $guest->{node}\n" if grep { $_ eq $tag } split /[;, ]/, ($guest->{tags} // "");
    }' "$TAG" "$(hostname -s)"
}

# ── Settings ─────────────────────────────────────────────────────────────────

choose_settings() {
  CT_HOSTNAME="${CT_HOSTNAME:-nocturne}"
  CT_CORES="${CT_CORES:-$(( $(nproc) < 2 ? $(nproc) : 2 ))}"
  CT_RAM_MB="${CT_RAM_MB:-4096}"
  CT_SWAP_MB="${CT_SWAP_MB:-512}"
  CT_DISK_GB="${CT_DISK_GB:-20}"
  CT_STORAGE="${CT_STORAGE:-$(default_storage rootdir local-lvm)}"
  TEMPLATE_STORAGE="${TEMPLATE_STORAGE:-$(default_storage vztmpl local)}"
  CT_BRIDGE="${CT_BRIDGE:-$(default_bridge)}"
  CT_VLAN="${CT_VLAN:-}"
  CT_IP="${CT_IP:-dhcp}"
  CT_GATEWAY="${CT_GATEWAY:-}"
  CTID="${CTID:-$(pvesh get /cluster/nextid)}"

  [[ -n "$CT_STORAGE" ]] || die "this node has no active storage that holds container disks"
  [[ -n "$TEMPLATE_STORAGE" ]] || die "this node has no active storage that holds container templates"

  if [[ -n "$SOURCE" ]]; then
    ask_domain_and_edge
    local problem
    # A default this node cannot take goes straight to the questions, with the reason.
    if problem=$(invalid_setting); then
      say "Container" "$problem"
      ask_container
    elif ! ask_yes "Container" "Create the container with these settings?

  Nocturne on ${BASE_DOMAIN}, HTTPS by $([[ "$EDGE" == proxy ]] && printf 'your reverse proxy' || printf 'Nocturne')
  Debian ${DEBIAN}, ID ${CTID}, hostname ${CT_HOSTNAME}
  ${CT_CORES} cores, ${CT_RAM_MB} MiB memory, ${CT_SWAP_MB} MiB swap
  ${CT_DISK_GB} GiB disk on ${CT_STORAGE}, template on ${TEMPLATE_STORAGE}
  Network: ${CT_BRIDGE}${CT_VLAN:+, VLAN $CT_VLAN}, ${CT_IP}

Select No to change them."; then
      ask_container
    fi
  fi

  [[ -n "${BASE_DOMAIN:-}" ]] || die "set BASE_DOMAIN to the domain Nocturne should answer on"
  require BASE_DOMAIN check_domain
  BASE_DOMAIN="${BASE_DOMAIN,,}"
  INSTALL_PROXY_BIND="${REQUESTED_PROXY_BIND:-$NEW_CONTAINER_PROXY_BIND}"
  PROXY_BIND="$INSTALL_PROXY_BIND"
  normalise_edge
  require_container_settings
}

ask_domain_and_edge() {
  ask_until text "Domain" \
    "The domain Nocturne answers on, such as nocturne.example.com. Every site you create gets a subdomain of it.

No domain? A free one from duckdns.org works." \
    "${BASE_DOMAIN:-}" check_domain
  BASE_DOMAIN="${ANSWER,,}"

  if [[ -z "${EDGE:-}" ]]; then
    ask_menu "HTTPS" "Who answers HTTPS for ${BASE_DOMAIN}?" \
      caddy "Nocturne. Forward ports 80 and 443 to it from your router" \
      proxy "My reverse proxy (nginx, Traefik, a Cloudflare Tunnel)"
    EDGE="$ANSWER"
  fi
  normalise_edge

  ask_duckdns_token "$EDGE" "$BASE_DOMAIN" "Leave it empty to set the record yourself."
}

# The third argument is what an empty answer does.
ask_duckdns_token() {
  local edge="$1" domain="$2" otherwise="$3"
  [[ "$edge" == caddy && -z "${DUCKDNS_TOKEN:-}" && "$domain" == *.duckdns.org ]] || return 0
  local keeps=""
  [[ -n "${PUBLIC_IP:-}" ]] || keeps=" The container keeps the token, for root only, to move the record when the address changes."
  ask_secret "DuckDNS" \
    "Paste your DuckDNS token and the record for ${domain} is set to your public address.${keeps} It is shown at the top of duckdns.org when you are signed in.

${otherwise}"
  DUCKDNS_TOKEN="$ANSWER"
}

ask_container() {
  ask_until text "Container ID" "The ID of the new container." "$CTID" check_ctid
  CTID="$ANSWER"
  ask_until text "Hostname" "The hostname of the container." "$CT_HOSTNAME" check_hostname
  CT_HOSTNAME="$ANSWER"
  ask_until text "CPU" "CPU cores. One is enough for one person." "$CT_CORES" check_cores
  CT_CORES="$ANSWER"
  ask_until text "Memory" "Memory in MiB. At least $MIN_RAM_MB; 4096 gives the database room to cache." "$CT_RAM_MB" check_ram
  CT_RAM_MB="$ANSWER"
  ask_until text "Swap" "Swap in MiB, or 0 for none." "$CT_SWAP_MB" check_swap
  CT_SWAP_MB="$ANSWER"
  ask_until text "Disk" "Disk in GiB. At least $MIN_DISK_GB; 20 holds years of a household's data." "$CT_DISK_GB" check_disk
  CT_DISK_GB="$ANSWER"
  ask_until text "Disk storage" "The storage for the disk. Storages that hold container disks: $(storages rootdir | paste -sd ' ')" "$CT_STORAGE" check_rootdir_storage
  CT_STORAGE="$ANSWER"
  ask_until text "Template storage" "The storage for the Debian $DEBIAN template the container is made from. Storages that hold templates: $(storages vztmpl | paste -sd ' ')" "$TEMPLATE_STORAGE" check_template_storage
  TEMPLATE_STORAGE="$ANSWER"
  ask_until text "Network" "The bridge to connect to. Bridges here: $(bridges | paste -sd ' ')" "$CT_BRIDGE" check_bridge
  CT_BRIDGE="$ANSWER"
  ask_until text "VLAN" "A VLAN tag, or empty for none." "$CT_VLAN" check_vlan
  CT_VLAN="$ANSWER"
  ask_until text "Address" "dhcp, or a static address with its prefix length, such as 192.168.1.50/24.

With EDGE=caddy your router forwards ports to this address, so a static address (or a DHCP reservation) keeps that working." "$CT_IP" check_ip
  CT_IP="$ANSWER"
  if [[ "$CT_IP" != dhcp ]]; then
    ask_until text "Gateway" "The gateway for ${CT_IP}." "$CT_GATEWAY" check_gateway
    CT_GATEWAY="$ANSWER"
  fi
}

# ── The container ────────────────────────────────────────────────────────────

# The newest amd64 template in the names on stdin, one per line.
newest_template() {
  awk -v prefix="debian-$DEBIAN-standard_" 'index($0, prefix) == 1 && /_amd64\.tar\./' | sort -V | tail -n 1
}

pick_template() {
  local name
  name=$(pveam available --section system 2>/dev/null | awk '{print $2}' | newest_template)
  if [[ -z "$name" ]]; then
    # Offline, settle for one this node already has.
    name=$(pveam list "$TEMPLATE_STORAGE" 2>/dev/null | awk '{print $1}' | sed -n 's|^.*:vztmpl/||p' | newest_template)
  fi
  printf '%s' "$name"
}

ensure_template() {
  pveam update >/dev/null 2>&1 || warn "could not refresh the template list; using what this node has"
  TEMPLATE=$(pick_template)
  [[ -n "$TEMPLATE" ]] || die "found no Debian $DEBIAN template for amd64, online or on $TEMPLATE_STORAGE"
  if ! grep -qx -- "$TEMPLATE_STORAGE:vztmpl/$TEMPLATE" < <(pveam list "$TEMPLATE_STORAGE" | awk '{print $1}'); then
    info "downloading $TEMPLATE"
    pveam download "$TEMPLATE_STORAGE" "$TEMPLATE" >/dev/null \
      || die "could not download $TEMPLATE to $TEMPLATE_STORAGE"
  fi
  info "template $TEMPLATE"
}

create_container() {
  local net="name=eth0,bridge=$CT_BRIDGE,ip=$CT_IP"
  [[ "$CT_IP" == dhcp ]] || net+=",gw=$CT_GATEWAY"
  [[ -z "$CT_VLAN" ]] || net+=",tag=$CT_VLAN"

  # nesting and keyctl are what Docker needs in an unprivileged container. The tag
  # goes on at creation, so a run interrupted after this line finds the container.
  pct create "$CTID" "$TEMPLATE_STORAGE:vztmpl/$TEMPLATE" \
    --hostname "$CT_HOSTNAME" \
    --cores "$CT_CORES" \
    --memory "$CT_RAM_MB" \
    --swap "$CT_SWAP_MB" \
    --rootfs "$CT_STORAGE:$CT_DISK_GB" \
    --net0 "$net" \
    --features nesting=1,keyctl=1 \
    --unprivileged 1 \
    --onboot 1 \
    --ostype debian \
    --timezone host \
    --tags "$TAG" \
    --description "Nocturne for ${BASE_DOMAIN}. Update or repair it by running the Proxmox installer on this node again: @@DOCS@@/installation/proxmox" \
    >/dev/null
  info "created container $CTID with Debian $DEBIAN"
}

ensure_running() {
  if [[ "$(pct status "$CTID" | awk '{print $2}')" != running ]]; then
    pct start "$CTID"
    info "started container $CTID"
  fi
}

# A run again keeps the container's network, so the message says how to change it. A container
# that Nocturne is not installed in holds nothing, so removing it and starting again is safe.
ensure_network() {
  local deadline=$((SECONDS + 180)) net fix
  until pct exec "$CTID" -- getent hosts github.com >/dev/null 2>&1; do
    if (( SECONDS >= deadline )); then
      net=$(pct config "$CTID" | sed -n 's/^net0: //p')
      fix="Correct it with: pct set $CTID --net0 '<settings>'"
      if ! installed_in; then
        fix+=", or remove the container with: pct destroy $CTID --purge"
      fi
      die "container $CTID cannot reach github.com. Its network is: $net. $fix. Then run this again."
    fi
    sleep 3
  done
}

# The tools install.sh requires that the Debian template can lack.
ensure_packages() {
  # shellcheck disable=SC2016 # expanded inside the container
  pct exec "$CTID" -- env LANG=C.UTF-8 LC_ALL=C.UTF-8 bash -c '
    set -e
    missing=()
    command -v curl >/dev/null || missing+=(curl)
    command -v openssl >/dev/null || missing+=(openssl)
    [[ -f /etc/ssl/certs/ca-certificates.crt ]] || missing+=(ca-certificates)
    if (( ${#missing[@]} )); then
      export DEBIAN_FRONTEND=noninteractive
      apt-get update -qq
      apt-get install -y -qq "${missing[@]}" >/dev/null
    fi'
}

push_installer() {
  pct push "$CTID" "$WORK/install.sh" "$INSTALLER_IN_CT" --perms 0700 \
    || die "could not copy the installer into container $CTID"
}

install_docker() {
  # shellcheck disable=SC2016 # expanded inside the container
  pct exec "$CTID" -- bash -c '
    export LANG=C.UTF-8 LC_ALL=C.UTF-8
    NOCTURNE_INSTALL_LIB=1 . "$1"
    ensure_docker' _ "$INSTALLER_IN_CT"
}

docker_in_container() { pct exec "$CTID" -- env LANG=C.UTF-8 LC_ALL=C.UTF-8 docker "$@" < /dev/null 2>&1; }

docker_not_checked() {
  warn "could not check that Docker starts containers. The installation continues. Docker reported:"
  printf '%s\n' "$1" >&2
}

# Runs every time: after a blocked run Docker is already there, and can still be blocked. The image is
# pulled apart from the start, so that a refused permission can only come from the start. The bridge
# gives the container a network of its own, as Nocturne's have: setting that up is what older AppArmor
# rules of the node refuse (https://bugzilla.proxmox.com/show_bug.cgi?id=7006).
check_docker() {
  local said
  log "Docker in container $CTID"
  install_docker || stopped
  if ! docker_in_container image inspect hello-world >/dev/null \
     && ! said=$(docker_in_container pull --quiet hello-world); then
    docker_not_checked "$said"
    return 0
  fi
  if said=$(docker_in_container run --rm --pull never --network bridge hello-world); then
    info "Docker can start containers"
  elif grep -qiE '(permission|access) denied|operation not permitted' <<< "$said"; then
    warn "Docker cannot start a container in container $CTID. Docker reported:"
    printf '%s\n\n' "$said" >&2
    info "The AppArmor rules of this node probably block Docker. How to fix that:"
    info "$DOCKER_HELP"
    stopped
  else
    docker_not_checked "$said"
  fi
}

INSTALLER_SETTINGS=(BASE_DOMAIN EDGE DUCKDNS_TOKEN NOCTURNE_VERSION DNS_WAIT_MINUTES PUBLIC_IP)

# The installer reads its settings one per line, so a line break would start another setting.
# PROXY_BIND and PROXY_PORT need no check here: main takes only an address and a port number.
require_one_line_settings() {
  local name
  for name in "${INSTALLER_SETTINGS[@]}"; do
    [[ "${!name:-}" != *$'\n'* ]] || die "$name holds a line break. Give it on one line."
  done
}

# Settings the caller gave. An unset one stays unset, so the installer keeps what it remembers.
installer_env() {
  local name
  for name in "${INSTALLER_SETTINGS[@]}"; do
    [[ -z "${!name:-}" ]] || printf '%s=%s\n' "$name" "${!name}"
  done
  printf 'NOCTURNE_INSTALL_TYPE=proxmox\n'
  [[ -z "$INSTALL_PROXY_BIND" ]] || printf 'PROXY_BIND=%s\n' "$INSTALL_PROXY_BIND"
  [[ -z "$REQUESTED_PROXY_PORT" ]] || printf 'PROXY_PORT=%s\n' "$REQUESTED_PROXY_PORT"
}

# The settings travel as a file and are exported by a builtin, never as arguments, which any
# process on the node could read. pct exec passes the node's locale, which the Debian template
# does not have, hence C.UTF-8. Asked here or not at all: a question inside the container would
# wait on a terminal it may not have. Called where errexit is off, so each step checks itself.
run_installer() {
  (umask 077; installer_env > "$WORK/install.env") || die "could not write the installer's settings"
  SETTINGS_IN="$CTID"
  pct push "$CTID" "$WORK/install.env" "$INSTALLER_ENV_IN_CT" --perms 0600 \
    || die "could not copy the installer's settings into container $CTID"
  # shellcheck disable=SC2016 # expanded inside the container
  pct exec "$CTID" -- bash -c '
    while IFS= read -r setting; do export "$setting"; done < "$1"
    rm -f "$1"
    export LANG=C.UTF-8 LC_ALL=C.UTF-8 NOCTURNE_NO_PROMPT=1
    exec bash "$2"' _ "$INSTALLER_ENV_IN_CT" "$INSTALLER_IN_CT"
}

# A setting the installer in the container remembers, or nothing.
container_setting() {
  pct exec "$CTID" -- sed -n "s/^$1=//p" /opt/nocturne/install.env 2>/dev/null || true
}

remembers_duckdns_token() { pct exec "$CTID" -- grep -q '^DUCKDNS_TOKEN=.' /opt/nocturne/install.env 2>/dev/null; }

# The edge the installer will use: the one asked for, else the one the container remembers.
container_edge() {
  local edge="${EDGE:-}"
  [[ -n "$edge" ]] || edge=$(container_setting EDGE)
  printf '%s' "${edge:-caddy}"
}

# Before the installer, which waits for DNS and then for HTTPS: Let's Encrypt reaches the
# container only once the router forwards to it, and its address is known only now.
forward_notice() {
  [[ "$(container_edge)" == caddy ]] || return 0
  local ip
  ip=$(container_ip)
  info "On your router, forward ports 80 and 443 (TCP, and UDP 443) to ${ip:-the container}, if you have not."
  info "The installer waits for DNS and for the first certificate, which need that forward."
}

# Whether the installer got far enough to remember its settings in the container.
installed_in() { pct exec "$CTID" -- test -s /opt/nocturne/install.env 2>/dev/null; }

container_ip() { pct exec "$CTID" -- hostname -I 2>/dev/null | awk '{print $1}'; }

stopped() {
  printf '\n'
  info "The installer stopped. Nothing is lost: fix what it reported and run this again,"
  info "which finds container $CTID and resumes from wherever it stopped."
  exit 1
}

summary_node() {
  local ip edge
  ip=$(container_ip)
  edge=$(container_setting EDGE)
  log "Container $CTID"
  info "Address: ${ip:-unknown}. Shell: pct enter $CTID"
  if [[ "${edge:-caddy}" == caddy ]]; then
    info "On your router, forward ports 80 and 443 (TCP, and UDP 443) to ${ip:-the container}."
    if grep -q '^net0:.*ip=dhcp' < <(pct config "$CTID"); then
      info "The address comes from DHCP. Reserve it in your router so the forward keeps working."
    fi
  fi
  info "Update or repair: run the same command on this node again."
}

# ── Main ─────────────────────────────────────────────────────────────────────

main() {
  require_node
  require_dns_wait
  require_public_ip
  normalise_version
  require_one_line_settings
  [[ -z "$REQUESTED_PROXY_BIND" ]] || require_bind_address "$REQUESTED_PROXY_BIND"
  [[ -z "$REQUESTED_PROXY_PORT" ]] || require_proxy_port "$REQUESTED_PROXY_PORT"

  local found=()
  mapfile -t found < <(tagged_containers)

  if [[ -n "${CTID:-}" ]] && pct status "$CTID" >/dev/null 2>&1; then
    is_tagged "$CTID" \
      || die "container $CTID exists and does not carry the tag \"$TAG\", so it is not Nocturne's. Choose another CTID, or leave CTID unset."
    found=("$CTID")
  elif [[ -z "${CTID:-}" && ${#found[@]} -gt 1 ]]; then
    die "containers ${found[*]} all carry the tag \"$TAG\". Set CTID to the one to update."
  elif [[ -n "${CTID:-}" ]]; then
    found=()
  fi

  local elsewhere
  if [[ -z "${CTID:-}" && ${#found[@]} -eq 0 ]] && elsewhere=$(tagged_elsewhere) && [[ -n "$elsewhere" ]]; then
    die "Nocturne's container is on another node of this cluster (container and node: ${elsewhere//$'\n'/, }). Run this on that node to update it, or set CTID to make another container here."
  fi

  if [[ ${#found[@]} -eq 1 ]]; then
    CTID="${found[0]}"
    ensure_running
    local name
    name=$(pct config "$CTID" | sed -n 's/^hostname: //p')
    if installed_in; then
      if [[ -n "$SOURCE" ]] && ! ask_yes "Update" "Container $CTID ($name) runs Nocturne.

Update Nocturne in it, and repair what is not as it should be? The keys, passwords and data stay as they are."; then
        cancelled
      fi
      [[ -z "${BASE_DOMAIN:-}" ]] || require BASE_DOMAIN check_domain
      [[ -z "${EDGE:-}" ]] || normalise_edge
      INSTALL_PROXY_BIND="$REQUESTED_PROXY_BIND"
      if [[ -n "$SOURCE" ]] && ! remembers_duckdns_token; then
        local domain="${BASE_DOMAIN:-$(container_setting BASE_DOMAIN)}"
        ask_duckdns_token "$(container_edge)" "${domain,,}" "Leave it empty to keep the record as it is."
      fi
    else
      # The tag goes on at creation, so a first run that stopped before the installer saved its
      # settings leaves a container with nothing to update. It is finished as a new installation.
      if [[ -n "$SOURCE" ]]; then
        ask_yes "Finish" "Container $CTID ($name) was made for Nocturne, and the installation in it did not finish.

Finish it now?" || cancelled
        ask_domain_and_edge
      fi
      [[ -n "${BASE_DOMAIN:-}" ]] \
        || die "Nocturne is not installed in container $CTID yet. Set BASE_DOMAIN, and EDGE if you use your own reverse proxy, as for a new installation."
      require BASE_DOMAIN check_domain
      BASE_DOMAIN="${BASE_DOMAIN,,}"
      INSTALL_PROXY_BIND="${REQUESTED_PROXY_BIND:-$NEW_CONTAINER_PROXY_BIND}"
      PROXY_BIND="$INSTALL_PROXY_BIND"
      normalise_edge
    fi
    if [[ -n "$SOURCE" ]]; then clear; fi
    log "Nocturne in container $CTID"
  else
    choose_settings
    if [[ -n "$SOURCE" ]]; then clear; fi
    log "Container $CTID for Nocturne on $BASE_DOMAIN"
    ensure_template
    create_container
    ensure_running
  fi

  info "waiting for its network"
  ensure_network
  ensure_packages
  push_installer
  check_docker

  forward_notice
  log "Installing Nocturne in container $CTID"
  local status=0
  run_installer || status=$?
  case "$status" in
    0) summary_node ;;
    "$DNS_PENDING")
      summary_node
      exit "$DNS_PENDING"
      ;;
    *) stopped ;;
  esac
}

main "$@"
