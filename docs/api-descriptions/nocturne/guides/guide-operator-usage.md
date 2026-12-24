---
displayName: Tenant usage for operators
standalone: true
---
How the operator of an instance reads the usage of each tenant: the day that data last arrived, the day that people last signed in, the health of each connector, and which features a tenant uses.

Use it to find tenants that never got data flowing, sites that went quiet, connectors that fail, and features that nobody uses. Any operator can use it, on any instance with more than one tenant.

## What it does not contain

The summary contains dates, counts, settings and coarse categories only. It never contains:

- A time of day. Each date is a UTC calendar date (`YYYY-MM-DD`). Only `generatedAt` has a time, and that is the time of the read.
- Glucose, treatment or other health values. `lastReadingOn` is the date of the newest reading, not its value.
- The text of a connector error. Nocturne reads the stored message on the server, puts it in one category, and sends only the category.
- Client addresses or user agents.
- Names, user names or email addresses of members.
- Labels that members give to devices, guest links, chat links or apps.

Nocturne does not record any metric for this endpoint, and it does not keep a copy of the summary. The values come from data that each tenant already holds.

## Read the summary

```http
GET /api/v4/admin/tenants/usage-summary?limit=100&offset=0
X-Instance-Key: <SHA-256 of the instance key, in hex>
X-Instance-Service: <your service name>
```

Only the instance key can read the summary. A person, including a platform administrator, gets `403 Forbidden`.

| Parameter | Rules |
| --- | --- |
| `tenantId` | Optional. Returns only this tenant. An unknown tenant gives an empty list. |
| `offset` | Optional. The number of tenants to skip. The default is `0`. |
| `limit` | Optional. From `1` to `500`. The default is `100`. |

The tenants are in the order of their id. To read all of them, increase `offset` by `limit` until a page has fewer than `limit` tenants. Demo tenants are not in the summary, because their data is synthetic.

## The response

The response has `generatedAt`, the UTC time of the read, and `tenants`, one entry for each tenant on the page. The schema of the operation gives the full shape.

All dates are UTC calendar dates. A date is `null` when the event did not occur.

| Field | Meaning |
| --- | --- |
| `lastReadingOn` | The date of the newest glucose reading. |
| `onboardingCompletedOn` | The date that the owner completed or skipped the first setup. |
| `setupHubEnrolledOn` | The date that the tenant started to use the setup hub. |
| `lastOwnerLoginOn` | The date of the newest sign-in of a person who owns the tenant. A sign-in is for an account, not for one tenant. |
| `lastMemberActivityOn` | The date of the newest request to the tenant from a member. |
| `memberCount` | The people who have access now, owners included. System accounts, the demo account, accounts that are not active and memberships that ended are not counted. |
| `membersActiveLast7Days` | The members in `memberCount` who made a request in the last 7 days. |
| `connectors` | One entry for each connector that the tenant set up: `type`, `enabled`, `status`, `lastSuccessfulSyncOn`, `lastErrorOn` and `errorCategory`. `type` is the connector id, such as `dexcom`, which tells the brand of the person's device. |
| `alertRuleCount` | The alert rules, on or off. |
| `alertChannelTypes` | The different channel types that the alert rules use. |
| `savedReportCount` | The custom reports that are not deleted. |
| `trackerCount`, `clockFaceCount` | The trackers and the clock faces. |
| `guestLinkCount` | The guest links that are not revoked and not expired. |
| `publicShareEnabled`, `shareLastAccessedOn` | Whether the public link is on, and the last date that someone opened it. |
| `clientDevices` | One entry for each kind of paired app (`kind`), with the newest date that an app of that kind was seen (`lastSeenOn`). |
| `chatIdentityLinked` | Whether a chat account (Discord, Telegram and others) has an active link to the tenant. |
| `oauthClientCount` | The apps that registered with the tenant. |
| `coachMarksSeenCount` | The in-app hints that members saw or closed, added up for all members. |

### Connector status

Two dates on the same day cannot tell you which event came last, so use `status` to find connectors that fail.

| `status` | Meaning |
| --- | --- |
| `healthy` | The last sync completed, and it is not older than the stale limit of the connector. |
| `failing` | The last sync stopped with an error. The connector pages show this as an error. |
| `stale` | The last sync completed, but it is older than the stale limit of the connector. The limit is from 30 minutes to 6 hours, and it is the same limit that the data source page uses. |
| `never_synced` | No sync has completed. |

`status` does not look at `enabled`. A connector that is off is usually `stale` or `never_synced`.

### Connector error categories

| `errorCategory` | Meaning |
| --- | --- |
| `none` | The connector has no error now. |
| `auth` | The service did not accept the sign-in or the credentials. The person must usually do something. |
| `rate_limited` | The service limited the number of requests. |
| `network` | Nocturne could not connect to the service, or the sync took too long. |
| `upstream` | The service had an error, or it sent data that Nocturne cannot read. |
| `config` | A setting of the connector is missing or not correct. |
| `unknown` | The error is not in a category above. |

A successful sync clears the error, so `errorCategory` is `none` again after the next successful sync.

## How it reads the database

Each tenant's data is in tables that row level security keeps to that tenant. The endpoint reads a page of tenants in a small, fixed number of database round trips, however many tenants are on the page. For the tables that belong to one tenant, it sets the tenant for each tenant's statements in one transaction, and each statement also names its tenant. It never reads two tenants in one statement.

## Keep the data protection key apart from database backups

Nocturne encrypts the keys that protect authenticator app secrets, sign-in provider (OIDC) client secrets and the server signing key with `DATA_PROTECTION_KEY`. The installers write it to `.env` with the other secrets. The database does not hold it.

- Keep a copy of `.env` in a different location from your database backups. A person who has a database backup and `DATA_PROTECTION_KEY` can read authenticator app secrets, sign-in provider (OIDC) client secrets and the server signing key.
- If you lose `DATA_PROTECTION_KEY`, Nocturne does not start until you set the original value again. You cannot recover it from the database.
- As a last resort only, if you cannot find the original value, delete the encrypted keys and the data that only they can read:
  1. Put a new value in `DATA_PROTECTION_KEY`, for example from `openssl rand -hex 32`.
  2. Stop the API. Keep PostgreSQL running.
  3. Connect to the database as the PostgreSQL superuser of the bundled container (`POSTGRES_USERNAME`, with the password `POSTGRES_PASSWORD`), or as `nocturne_migrator`, which owns the tables. Run this as one command, so that it runs in one transaction:
     `DELETE FROM "DataProtectionKeys"; DELETE FROM totp_credentials; DELETE FROM trusted_devices; DELETE FROM peer_signing_keys`
  4. Start the API. Nocturne makes new keys and encrypts them with the new value.

  The Docker Compose and Portainer installation guides give the exact commands. This loses:
  - Authenticator app setups. Each person who used an authenticator app signs in without a code until they set it up again. Trusted devices are removed.
  - The client secrets of sign-in providers (OIDC) that Nocturne stores. The providers stay on, but nobody can sign in with such a provider until its client secret is entered again, and the sign-in page does not show it. If no administrator of a site can sign in another way, that site is in recovery mode. Providers set in the configuration are not changed.
    - A platform administrator who can still sign in, for example with a passkey, enters each secret again. In Nocturne, go to Settings, Administration, Identity providers. The list shows which providers need their client secret.
    - If no platform administrator can sign in, use the instance key. See "Sign in again after a key reset" below.
  - The identity of this server to other servers that link to it. Nocturne makes a new identity, and each of those servers must approve it again.
  - Guest-link sessions. Each guest needs a new guest link.
- If `DATA_PROTECTION_KEY` is not set, these keys are not encrypted in the database. Nocturne writes a warning to the log at each start, and each platform administrator gets a notification. To encrypt them, set `DATA_PROTECTION_KEY` in `.env` and start Nocturne again, or run the install script again. When Nocturne starts, it encrypts the stored keys. Data that these keys protect stays readable.

### Sign in again after a key reset

If no platform administrator can sign in after the reset, use the instance key. A request with the instance key acts as a platform administrator. Send it to the API, not to the public site: the web server removes the instance key headers from each request that goes through it.

With the Docker Compose bundle, run these commands in the directory with the Compose files and `.env` (`/opt/nocturne` on a server that the install script made). On a server that the install script made, only root can read `.env`, so first open a root shell (`sudo -i`, then `cd /opt/nocturne`). Run the commands only on a server that no untrusted user can log in to: while a command runs, the process list of the server shows the `X-Instance-Key` value. The API is available only in the Compose network, so `curl` runs in a container that uses the network of the API container. If you start Nocturne with `-f` options, add them to `docker compose` here too. Put the address of the site in `SITE`, as people open it, for example `mysite.example.com`.

```sh
SITE=mysite.example.com
KEY_HASH="$(printf '%s' "$(sed -n 's/^INSTANCE_KEY=//p' .env)" | sha256sum | cut -d' ' -f1)"
nocturne_api() {
  docker run --rm --network "container:$(docker compose ps -q nocturne-api)" curlimages/curl -sS \
    -H "Host: $SITE" \
    -H "X-Instance-Key: $KEY_HASH" \
    -H "X-Instance-Service: operator" \
    -H "Content-Type: application/json" \
    "$@"
}
```

`X-Instance-Key` is the SHA-256 of `INSTANCE_KEY`, in lowercase hex. `X-Instance-Service` must be present. Its value can be any name. On a different installation, send the same headers to port 8080 of the API container.

To enter the client secret of a provider again:

If the providers are set in the configuration (`Oidc:Providers`), the reset did not change them, and you do not need these steps. To find out, send `nocturne_api http://localhost:8080/api/v4/admin/oidc-providers/config-managed`. The response is `"isConfigManaged": true` when the providers come from the configuration.

1. List the providers. A provider with `"clientSecretUnreadable": true` needs its client secret again. Find its `id`.

   ```sh
   nocturne_api http://localhost:8080/api/v4/admin/oidc-providers
   ```

2. Send the provider back with its client secret. The request replaces each field of the provider, so copy the JSON of the provider from the list and add `clientSecret`. Nocturne ignores the `id`, `hasSecret` and `clientSecretUnreadable` fields of the copy.

   ```sh
   nocturne_api -X PUT http://localhost:8080/api/v4/admin/oidc-providers/<provider id> \
     --data '{"name": "...", "issuerUrl": "...", "clientId": "...", "clientSecret": "<client secret>", "scopes": [...], "claimMappings": {...}, "defaultRoles": [...], "isEnabled": true, "displayOrder": 0, "providerType": "Oidc", "oAuth2": null}'
   ```

   The response is the provider, with `"clientSecretUnreadable": false`. Do this for each provider that needs its secret.

To let an owner add a passkey:

1. List the sites on this server. Find the `id` of the site.

   ```sh
   nocturne_api http://localhost:8080/api/v4/admin/tenants
   ```

2. Read the members of that site. Find the `subjectId` of a member who has the role with the slug `owner`. Choose a member with `"isPlatformAdmin": true` if there is one: that member can then enter the client secrets in Nocturne.

   ```sh
   nocturne_api http://localhost:8080/api/v4/admin/tenants/<tenant id>
   ```

3. Make a recovery code for that member. The response has `code` and `expiresAt`. The code works one time, for 24 hours.

   ```sh
   nocturne_api -X POST http://localhost:8080/api/v4/admin/tenants/<tenant id>/members/<subject id>/recovery-code
   ```

4. Send the owner this link: `https://<site>/auth/recovery?code=<code>`, with the address of that site. The owner opens it and adds a passkey. If the owner is a platform administrator, they can then enter the client secrets in Nocturne.
