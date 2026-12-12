# Nocturne

This app runs all of Nocturne on your Home Assistant: the database, the API, the web app and the
HTTPS server. It keeps its data in the app, and Home Assistant backups include it.

## Before you start

- **A domain name.** Nocturne gives each site its own subdomain, so the DNS provider must support
  wildcard records. If you do not have a domain, a free one from [DuckDNS](https://www.duckdns.org)
  is sufficient. Nocturne needs a name of its own: do not use the address of Home Assistant.
- **HTTPS.** Passkeys work only on HTTPS. Choose one of the three ways in the `https` option.
- **Memory.** Nocturne uses about 1.5 GB of memory. A Raspberry Pi 4 or 5 with 4 GB or more is
  sufficient.

## Configuration

1. Set **Domain** to your domain, such as `nocturne.example.com`.
2. Choose **HTTPS**:

   | Option | When to use it | What you do |
   | --- | --- | --- |
   | `lets_encrypt` | Nocturne is reachable from the internet. | On your router, forward ports 80 and 443 to Home Assistant. Create two DNS records, `nocturne.example.com` and `*.nocturne.example.com`, that point at your public address. |
   | `certificate_files` | You already have a certificate for the domain in `/ssl`, for example from the Let's Encrypt app. | Set **Certificate file** and **Private key file**. A certificate that includes `*.nocturne.example.com` lets you make more than one site. Restart this app after the certificate is renewed. |
   | `reverse_proxy` | You already use a reverse proxy, such as the NGINX Proxy Manager or Cloudflared app. | In the **Network** section, clear the ports 80 and 443. Point your proxy at `http://<this app's hostname>:@@PROXY_PORT@@`. The log shows the hostname at start. |

3. Select **Save**, then **Start**. Read the **Log** tab: it tells you what to do next, or what to
   change if a setting is wrong.
4. Open `https://nocturne.example.com`. You create your first site and the owner account there.

The first start takes a few minutes, because Nocturne makes its database.

### DuckDNS

With a DuckDNS name such as `yourname.duckdns.org`, set **Domain** to `yourname.duckdns.org`. The
DuckDNS app in Home Assistant keeps the record pointed at your public address, and DuckDNS answers
for every subdomain of your name.

### A reverse proxy

Your proxy must forward `nocturne.example.com`, `*.nocturne.example.com` and
`*.share.nocturne.example.com` to this app. It must keep the `Host` header and set the
`X-Forwarded-Proto` and `X-Forwarded-Host` headers. Another app reaches this app at
`http://<hostname>:@@PROXY_PORT@@` with no host port. Set a host port for `@@PROXY_PORT@@/tcp` only for a proxy on
another machine, and do not forward that port from the internet: it skips your proxy.

Nocturne believes client address headers only from private network addresses. To change that, set
**Trusted proxies**.

### A Home Assistant dashboard

To show Nocturne in a dashboard webpage card, set **Show in a dashboard** to the address you open
Home Assistant with, such as `https://ha.example.com:8123`.

## Your instance key

The instance key is the master credential of this installation. You use it for administrative
access to the API and to recover an account. The app writes it to `instance-key.txt` in the
folder `addon_configs/<this app>` of Home Assistant, which the File editor and Samba apps can open.
Save it in a password manager.

## Backups

Home Assistant stops this app while it makes a backup that includes it, because a copy of a
database that is in use may not restore. The backup holds the database and the keys that read it.
Keep them together: a database without its keys cannot be read.

## Updates

Home Assistant shows when an update is available. Install each update soon after it appears. Each
release of Nocturne updates a database from the release before it, and the app store offers only
the newest release. If the app does not start after an update, the log names the release that the
database needs; restore the backup that Home Assistant made before the update and ask for help in
the issues.

## Help

- [Nocturne documentation](https://getnocturne.dev/docs/installation/home-assistant)
- [Issues](@@SOURCE_REPOSITORY@@/issues)
