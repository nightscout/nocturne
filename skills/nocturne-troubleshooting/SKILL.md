---
name: nocturne-troubleshooting
description: Find why a Nocturne site fails. Use when it does not load, sign-in fails, HTTPS or share links fail, the API does not start, readings stop, an app gets 401 or 403, or alerts do not arrive.
license: AGPL-3.0
compatibility: Server checks need shell access to the Nocturne host. Site checks need a browser signed in to the site.
metadata:
  homepage: https://getnocturne.dev/docs
  source: https://github.com/nightscout/nocturne/tree/main/skills
---

# Troubleshooting a Nocturne site

Work from the symptom to the cause. Collect facts before you change anything: the exact error,
the address in the browser, and the log lines. Change one thing at a time, then check again.

## Rules for the agent

- Do not print, paste or log secrets: the instance key, `.env`, database passwords, API tokens.
  Mask them in any log extract you show.
- Ask before a command that deletes data, for example `docker compose down -v` or a delete of
  records in the app.
- On a managed service (for example nocturne.run), the person has no server. Only the site checks
  apply; for server faults they contact the provider.

## First facts

1. Is the site self-hosted or managed? Which install method (install script, Docker Compose,
   Proxmox, Home Assistant, Portainer)?
2. Which address fails: the base domain (`nocturne.example.com`), a site
   (`alice.nocturne.example.com`) or a share link (`<token>.share.nocturne.example.com`)?
3. Server state, in the install folder (`/opt/nocturne` for the install script):

```bash
sudo docker compose ps
sudo docker compose logs --tail 200 nocturne-api
sudo docker compose logs --tail 200 gateway
sudo journalctl -u nocturne --since "1 hour ago"
```

The services are `nocturne-api`, `nocturne-web`, `gateway`, `caddy` (the bundled HTTPS server),
`nocturne-postgres-server` and `watchtower`.

A general repair for an install-script server is to run the installer again:
`sudo /usr/local/sbin/nocturne-up`. It does not change keys, passwords or data.

## The site does not load

| Symptom | Cause and fix |
| --- | --- |
| The base domain works, site subdomains do not resolve or fail TLS | No wildcard DNS record, or a certificate without `*.<base domain>`. Add `*.<base domain> A <server IP>`. |
| Sites work, share links fail TLS | The certificate covers `*.<base domain>` only. Add `*.share.<base domain>`. |
| Certificate errors with Cloudflare DNS | The Cloudflare proxy is on. Set both records to DNS only (grey cloud). |
| The installer waits for DNS | The records do not resolve yet. Check with `dig +short <base domain>` and `dig +short test.<base domain>`. |
| **502 Bad Gateway** from the person's own proxy | Read the proxy's error log. `Connection refused`: the gateway is not published on port 8080. `SSL_do_handshake() failed`: the proxy uses `https://` to the gateway, which serves plain HTTP. `upstream sent too big header`: raise `proxy_buffer_size`. |
| **SSL error** on port 8080 | Something sends TLS to the gateway. Use `http://`. |
| A container restarts again and again | Read its log. For `nocturne-api`, see "The API does not start". |

## Docker does not start in a Proxmox container

The Proxmox installer stops with "The AppArmor rules of this node probably block Docker", or a
`docker` command in the container reports `permission denied` when a container starts. The AppArmor
rules of the node are older than Docker needs. Update Proxmox VE, stop and start the container from
the node, then run the installer again on the node. Follow the section "Docker does not start in the
container" of <https://getnocturne.dev/docs/installation/proxmox>. Do not loosen AppArmor for the
container.

## Sign-in fails

| Symptom | Cause and fix |
| --- | --- |
| **403** `Cross-site remote requests are forbidden` (or `Cross-site POST form submissions are forbidden`) | The reverse proxy does not send `Host`, `X-Forwarded-Proto: https` and `X-Forwarded-Host`. `docker compose logs gateway` shows the host each request arrived on; it must be the domain, not the upstream address. |
| **HTTPS Required** | The site was opened over plain HTTP on an address that is not `localhost`. Passkeys need HTTPS. Finish the TLS setup first. |
| The owner lost every passkey | Account recovery uses the instance key. Do not guess; follow <https://getnocturne.dev/docs/authentication/passkeys>. |

## The API does not start

Read `docker compose logs nocturne-api`. Messages and fixes:

- "was last migrated by a Nocturne release older than vX": each release upgrades only from the
  release before it. Run release vX (the log gives its image tag) once against the database,
  then start the new release. Nothing was changed.
- "was migrated by a newer Nocturne release": downgrades are not supported. Run that release or
  a later one.
- "PostgreSql:StartupMigrations is Verify, and the database lacks ... migration(s)": run the
  database step first: `docker compose run --rm --no-deps nocturne-api migrate`. See
  <https://getnocturne.dev/docs/updates>.
- A connection string or role error: the database passwords in `.env` do not match the database.
  The PostgreSQL passwords are read only when the volume is first created. The Docker Compose
  guide has the procedure for a lost `.env`.

## Readings stop or never arrive

1. Open **Site settings > Connectors & Apps** in the site. Each app, API token and connector is a
   connection with a status:
   - **Active**: a record in the last 15 minutes.
   - **Stopped**: no record in 15 minutes from a source that sends glucose or device status all
     the time. Check the app or the phone.
   - **Quiet**: no record in 15 minutes, from a source that sends only now and then. Normal.
   - **Waiting for first use**: the token or app has not reached Nocturne yet.
   - **Error**: a connector reported an error. Open it for the message. Usually the account
     credentials changed or the vendor account needs a new sign-in.
   - **Off** or **Revoked**: switched off, or access removed.
2. An uploader app (Loop, AAPS, Trio, xDrip+) that shows:
   - **401**: the token is wrong, revoked or expired. Loop shows this as a wrong secret.
   - **403**: the token lacks a permission. Make a new token with the missing permission;
     Nocturne does not change the permissions of an existing token. The permissions per app are
     at <https://getnocturne.dev/docs/connecting-apps/aid-app-keys>.
3. Records that arrived but could not be stored are listed under **Reports > Data quality >
   Rejected uploads**.
4. Check the address in the app: it must be the site address (`https://alice.nocturne.example.com`),
   not the base domain.

## Alerts do not arrive

- Device alarms on the CGM, pump or loop app must stay on. Nocturne alerts are an extra layer.
- Open **Alerts**. The rule must be enabled. A rule that shows **Waiting** has no usable data;
  the page names the data source and the cause.
- A rule with no channels fires and is recorded, but notifies no one. A chat channel appears only
  after that chat app is connected. Email needs setup (<https://getnocturne.dev/docs/alerts/email>).
- **Warning** and **Info** rules are silenced by Do not disturb unless "Also alert during Do Not
  Disturb" is ticked. **Critical** always gets through.
- Send a test alert from the rule to check the channel.
- Details: <https://getnocturne.dev/docs/alerts/when-an-alert-fires> and the
  `nocturne-alert-rules` skill.

## When to stop

If the cause is still unknown after these checks, collect the Nocturne image tags (`sudo docker compose
images`), the install method and the masked log lines. Then open an issue at
<https://github.com/nightscout/nocturne/issues>. Do not include health data or secrets in the
issue.
