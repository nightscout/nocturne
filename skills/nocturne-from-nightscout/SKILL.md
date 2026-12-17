---
name: nocturne-from-nightscout
description: Move from Nightscout to Nocturne. Use to import Nightscout history (by its API or MongoDB), run both side by side, move uploader and follower apps, and decide when to turn Nightscout off.
license: AGPL-3.0
compatibility: Needs a Nocturne site and its owner's sign-in, plus the Nightscout URL and API secret or the MongoDB connection string.
metadata:
  homepage: https://getnocturne.dev/docs
  source: https://github.com/nightscout/nocturne/tree/main/skills
---

# Moving from Nightscout to Nocturne

Nocturne implements the Nightscout API (V1 to V3), so apps that upload to or read from
Nightscout also work with Nocturne. A move has four parts: get a Nocturne site, bring the
history across, move the apps, then turn Nightscout off when the site says it is safe.

## Rules for the agent

- The person types the Nightscout API secret and any MongoDB connection string into Nocturne.
  Do not ask for them, and do not put them in commands or files.
- Do not tell the person to turn Nightscout off before the checks in step 5 pass, and not while
  an app still uploads only to Nightscout.
- Keep device alarms on throughout. Alerts in Nightscout do not move by themselves.

## 1. Get a Nocturne site

A managed provider (<https://getnocturne.dev/docs/managed-service>) or a self-hosted server (the
`nocturne-self-hosting` skill). The site's address is its own subdomain, for example
`https://alice.nocturne.example.com`. The import and the transition checks need the site
**owner** (full access).

## 2. Import the history

In the site, open **Legacy > Move from Nightscout** (also linked from **Site settings >
Connectors & Apps**). On **New migration**:

- **Nightscout API** (the usual choice): the Nightscout URL, and the API secret. A site that can be
  read without a secret can leave it blank.
- **MongoDB (advanced)**: the MongoDB connection string and the database name, for example
  `nightscout`. Use it when the Nightscout site no longer runs, or the API is too slow for a long
  history. The connection test also counts entries and treatments.
- **Date range** (optional): a start and an end day. Leave both empty for all of it.

Press the connection test first, then start. The import copies entries, treatments, device
statuses, profiles, foods and activities. It runs on the server: the person can close the page,
and **Progress** shows it again. One import runs at a time per site, and it can be cancelled.
**History** lists past imports with their results.

The same can be done through the API (full access): `POST /api/v4/migration/test`,
`POST /api/v4/migration/start`, `GET /api/v4/migration/{jobId}/status`,
`GET /api/v4/migration/history`.

## 3. Optional: run both side by side

To keep Nightscout working during the move, add the **Nightscout** connector in **Site settings
> Connectors & Apps**:

- **URL** and **API secret** of the Nightscout site.
- **Sync interval**: 1, 5 (default), 60 or 240 minutes.
- **History**: 30, 90 or 365 days, or all of it, for the first fill.
- **Write-back** (needs the API secret): sends records made in Nocturne back to Nightscout, so
  tools that still read Nightscout stay current.

While the connector runs, Nocturne gets new Nightscout records every interval. An import can also
start from the connector's saved details.

## 4. Move the apps

- **Uploaders** (Loop, AAPS, Trio, iAPS, xDrip+): change the Nightscout URL in the app to the
  Nocturne site address, and the API secret to a new Nocturne API token with only the permissions
  the app needs. Make one token per app and phone. The steps and the permissions per app are in
  the `nocturne-connect-data` skill and at
  <https://getnocturne.dev/docs/connecting-apps/aid-app-keys>.
- **A Nightscout secret moved to Nocturne** becomes a key with **All health data** at **Read &
  write**. That is more than Loop or AAPS needs: make a new key for each app, then revoke the old
  one.
- **Followers** (watch faces, Nightscout follower apps, Sugarmate): give them the site address
  and a read-only token. To share with people rather than apps, use Nocturne's sharing instead
  (public link, member invites, guest links: <https://getnocturne.dev/docs/sharing>).
- **Alerts**: rebuild the alarms the person relied on as Nocturne alert rules (the
  `nocturne-alert-rules` skill).

Move one app at a time, and check that its connection shows **Active** before the next.

## 5. Decide when to turn Nightscout off

**Legacy > Move from Nightscout > Status** shows:

- **Migration status**: the record counts from Nightscout by data type, and the last sync.
- **Write-back health**: **Healthy**, **Paused** when the Nightscout site refused a write (no API
  secret, or a wrong one), or **Failing** when the write-back breaker is open.
- **API compatibility**, when the compatibility check runs: how often Nocturne's API responses
  match the Nightscout site's.
- **Safe to disconnect**: **Not ready**, **Almost ready** or **Safe to disconnect**, with the
  blockers. It needs the Nightscout connector on and synced, healthy write-back with write-back
  on, and a compatibility score of at least 95% where the check runs.

The same report is at `GET /api/v4/nightscout-transition/status`.

When it shows **Safe to disconnect** and every app sends to Nocturne, turn the Nightscout
connector off. Keep the Nightscout database or a MongoDB export until the person is sure they no
longer need it.
