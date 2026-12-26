---
name: nocturne-self-hosting
description: Install, update, back up or move a self-hosted Nocturne server. Use for the install script, Docker Compose, Proxmox, Home Assistant, Portainer, DNS, HTTPS, the .env file or a reverse proxy.
license: AGPL-3.0
compatibility: Needs shell access to a Linux server with systemd, or a Proxmox VE node, or Home Assistant OS. Docs are at getnocturne.dev.
metadata:
  homepage: https://getnocturne.dev/docs/installation
  source: https://github.com/nightscout/nocturne/tree/main/skills
---

# Self-hosting Nocturne

Nocturne is an open-source diabetes data platform with a Nightscout-compatible API. One
installation serves many **sites** (tenants). Each site has its own subdomain under the
installation's base domain, for example `alice.nocturne.example.com`.

The full guides are at <https://getnocturne.dev/docs/installation>. Read the page for the
chosen method before you run commands that are not on this page. The docs index for agents is
<https://getnocturne.dev/llms.txt>.

## Rules for the agent

- Do not print, paste or log secrets: the instance key, the `.env` file, database passwords,
  API tokens. Tell the person where the value is. Do not ask them to send it to you.
- Ask before a command that deletes data, for example `docker compose down -v`.
- The person must do the steps that need their accounts: DNS records, router port forwards,
  the DuckDNS token. Give them the exact values to enter.

## 1. Choose the method

| The person has | Use | Guide |
| --- | --- | --- |
| A Linux server or VPS with root access (Ubuntu or Debian, systemd) | Install script | `/docs/installation/install-script` |
| A Proxmox VE 8.1+ node | Proxmox installer, which makes a container and runs the install script | `/docs/installation/proxmox` |
| Home Assistant OS or Supervised | The Nocturne app | `/docs/installation/home-assistant` |
| A Kubernetes cluster | The Helm chart | `/docs/installation/kubernetes` |
| Portainer | The Portainer template | `/docs/installation/portainer` |
| No server | Free Oracle Cloud server, then the install script | `/docs/installation/oracle-cloud` |
| A need to control each file, or data in a host directory | Docker Compose by hand | `/docs/installation/docker-compose` |
| Podman in place of Docker | The Docker Compose files with `podman compose`, never `podman-compose` | `/docs/installation/podman` |
| An existing PostgreSQL server | Bring your own PostgreSQL | `/docs/installation/byo-postgres` |
| No wish to run a server | A managed provider | `/docs/managed-service` |

All paths are under `https://getnocturne.dev`.

## 2. Check the prerequisites

- At least 2 GB of memory and 10 GB of free disk. A Raspberry Pi 4 or newer with a 64-bit
  system is sufficient.
- A domain whose DNS provider supports **wildcard** records. A free DuckDNS name is
  sufficient.
- Ports 80 and 443 open from the internet to the server, unless the person's own reverse proxy
  serves HTTPS.

## 3. DNS

Two A records, both to the public IP address of the server:

```text
nocturne.example.com      A   <server IP address>
*.nocturne.example.com    A   <server IP address>
```

- On Cloudflare, the proxy must be off for both records (grey cloud). Cloudflare's proxy cannot
  carry the certificates Nocturne issues for its subdomains.
- For a `duckdns.org` name, the installer sets the record when it gets the DuckDNS token.
  The server keeps the token in `/opt/nocturne/install.env` (root only) and moves the record when
  its public address changes. Never ask to see that file.
- Public share links use `*.share.<domain>`. The wildcard record already answers at that depth.

## 4. Install with the install script

```bash
curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/install.sh -o install.sh
sudo BASE_DOMAIN=nocturne.example.com bash install.sh
```

- The script installs Docker, writes keys and passwords to `/opt/nocturne/.env`, opens ports 80
  and 443 in ufw, and starts Nocturne when DNS resolves. It waits ten minutes for DNS, then the
  server continues to wait by itself.
- It ends by printing the **instance key**: the master credential for administrative API access
  and account recovery. The person must save it in a password manager.
- Running it again repairs almost any failure. It does not change keys or passwords that exist.
  It stays on the server as `sudo /usr/local/sbin/nocturne-up`.
- Own reverse proxy: add `EDGE=proxy` to the command. Nocturne then answers on
  `127.0.0.1:8080`. For a proxy on another computer, also set `PROXY_BIND=<LAN address>`. Never
  forward port 8080 from the internet.

Proxmox VE, in the node's **Shell**:

```bash
bash -c "$(curl -fsSL https://github.com/nightscout/nocturne/releases/latest/download/proxmox-install.sh)"
```

Home Assistant: add the app repository `https://github.com/nightscout/nocturne#home-assistant`,
install **Nocturne**, set **Domain** and an HTTPS option (`lets_encrypt`, `certificate_files` or
`reverse_proxy`), then start it. Nocturne needs a domain of its own, not the domain of Home
Assistant.

## 5. First site

Open `https://<base domain>`. The setup page names the first site and creates the owner account
with a passkey or a sign-in provider. Passkeys need HTTPS. Tell the person to register a second
passkey device soon, because there is no password to fall back on.

Then continue with the `nocturne-connect-data` skill, or <https://getnocturne.dev/docs/getting-started>.

## Configuration

Settings are environment variables in the `.env` file (`/opt/nocturne/.env` for the install
script). The release ships `.env.example`; the list is at
<https://getnocturne.dev/docs/configuration>.

- Required: `BASE_DOMAIN` (at least two labels, not an IP address), `INSTANCE_KEY` (at least 32
  characters; changing it signs everyone out), and `POSTGRES_PASSWORD`,
  `POSTGRES_MIGRATOR_PASSWORD`, `POSTGRES_APP_PASSWORD`, `POSTGRES_WEB_PASSWORD`.
- The PostgreSQL passwords are read only when the database volume is first created. Changing them
  later does not change the database roles.
- After an edit, apply it: `cd /opt/nocturne && sudo docker compose up -d`.

## Day-to-day operations (install script layout)

| Task | Command |
| --- | --- |
| Logs | `sudo journalctl -u nocturne` and `cd /opt/nocturne && sudo docker compose logs` |
| Logs of one service | `cd /opt/nocturne && sudo docker compose logs nocturne-api` (services: `nocturne-api`, `nocturne-web`, `gateway`, `caddy`, `nocturne-postgres-server`, `watchtower`) |
| Update everything | `cd /opt/nocturne && sudo docker compose pull && sudo docker compose up -d` |
| Get the latest compose file | `sudo /usr/local/sbin/nocturne-up` |
| Repair | `sudo /usr/local/sbin/nocturne-up` |

Watchtower updates the images daily, except Caddy and PostgreSQL. It does not update the compose
file.

**Backups:** keep a copy of `.env` off the server. Without it the database passwords and the
instance key are lost. The Docker Compose guide has the procedures to archive the database volume,
to recover from a lost `.env`, and to move to another server. On an install-script server, run
`sudo systemctl disable --now nocturne` on the old server before a move, and put `sudo` before each
`docker` command.

## Updates across releases

- The API applies database migrations when it starts. For one instance, stopping the old version
  and starting the new one is enough.
- Each release upgrades only from the release before it. If the API log says the database "was
  last migrated by a Nocturne release older than vX", run that release once, then the new one.
- For more than one API instance, or to start the new version beside the old one, run the
  database step on its own first: `docker compose run --rm --no-deps nocturne-api migrate`. See
  <https://getnocturne.dev/docs/updates>.

## Own reverse proxy

The proxy must send three headers. Without them sign-in loads but returns 403:

| Header | Value |
| --- | --- |
| `Host` | The original request host (selects the site) |
| `X-Forwarded-Proto` | `https` |
| `X-Forwarded-Host` | The original request host |

The certificate must cover the base domain, `*.<base domain>` and, for share links,
`*.share.<base domain>`. Configurations for nginx, Traefik, Caddy and Cosmos Cloud are at
<https://getnocturne.dev/docs/installation/reverse-proxy>.

For problems after the install, use the `nocturne-troubleshooting` skill.
