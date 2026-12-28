---
name: nocturne-api
description: Read or write diabetes data through the Nocturne API. Use to call the V4 API or the Nightscout-compatible V1 to V3 API, get a token with OAuth or an API token, or build an app or script on Nocturne.
license: AGPL-3.0
compatibility: Needs network access to a Nocturne site and a credential the site's owner gave or approved.
metadata:
  homepage: https://getnocturne.dev/docs/connecting-apps
  openapi: https://nocturne.run/openapi/nocturne.json
  source: https://github.com/nightscout/nocturne/tree/main/skills
---

# Using the Nocturne API

Nocturne serves two APIs on every site:

- **V4**, the native API: typed records, paginated responses, OAuth scopes. Official SDKs exist
  for it.
- **V1, V2 and V3**, compatible with Nightscout, so existing Nightscout clients and uploaders work
  without change.

Nocturne has no MCP server. Use the OpenAPI documents below as the source of truth for paths,
parameters and schemas, instead of guessing them.

## Rules for the agent

- Health data is private. Read only what the task needs, and do not send it to other services.
- Ask before any write or delete. A delete in Nocturne is not undone by a new upload.
- Do not give insulin doses, treatment decisions or changes to therapy settings from the data.
  Describe the data; send therapy questions to the person's care team.
- Do not print tokens. Read them from an environment variable or a secret store.
- Request the narrowest scope that does the job.

## Addresses

Each site has its own address: the site's subdomain, for example
`https://alice.nocturne.example.com` or `https://alice.nocturne.run`. Send API calls and OAuth
requests to the site address, not the base domain.

| What | Where |
| --- | --- |
| V4 OpenAPI document | `https://<base domain>/openapi/nocturne.json` (hosted copy: <https://nocturne.run/openapi/nocturne.json>) |
| V1 to V3 OpenAPI document | `https://<base domain>/openapi/nightscout.json` (hosted copy: <https://nocturne.run/openapi/nightscout.json>) |
| Interactive reference | <https://getnocturne.dev/scalar> |
| OAuth server metadata (RFC 8414) | `https://<site>/.well-known/oauth-authorization-server` |
| SDKs (TypeScript, C#, Python, Java, Kotlin, Swift, Rust) | <https://getnocturne.dev/docs/sdks> |

The V4 document is large (more than 700 paths). Search it for the tag or path you need rather
than reading all of it.

## Credentials

Pick by who uses it:

1. **A script or tool for the site owner**: an API token. The owner makes it in **Site settings >
   Connectors & Apps > Add a connection > An app on your phone or computer > Create API token**,
   with only the permissions needed. Tokens start with `noc_`. Send one of:
   - `Authorization: Bearer noc_...`
   - `?token=noc_...` (Nightscout style)
   - `api-secret: <token>` header, as Nightscout clients do (the SHA-1 hash of the token also
     works)
2. **An app that other people use**: OAuth 2.0 authorisation code with PKCE. Every client is a
   public client, with no client secret.
   - Register: `POST /api/oauth/register` (RFC 7591) with `client_name`, `software_id`,
     `redirect_uris`, `scope`. Each registration is a new `client_id`; store it with the tokens.
     A client not used to sign in within 24 hours is removed.
   - Authorise: `GET /api/oauth/authorize` with `response_type=code`, `code_challenge`,
     `code_challenge_method=S256`, `state`.
   - Token: `POST /api/oauth/token` (form encoded), `grant_type=authorization_code` with
     `code_verifier`.
   - Refresh: `grant_type=refresh_token`. Refresh tokens rotate: store the new one each time. If
     the answer is lost, refresh again with the token you have. Once a replacement was used, a
     replayed old refresh token revokes the whole grant.
   - Revoke: `POST /api/oauth/revoke`.
   - Guide: <https://getnocturne.dev/docs/connecting-apps>
3. **A device with no browser or a small screen**: the device authorisation flow,
   `POST /api/oauth/device`, then poll `/api/oauth/token` with
   `grant_type=urn:ietf:params:oauth:grant-type:device_code` at the given `interval`. Guide:
   <https://getnocturne.dev/docs/connecting-apps/device-flow>

### Scopes

`health.read` and `health.readwrite` cover all health data (glucose, treatments, devices, therapy
settings, heart rate, steps, sleep, food). Narrower scopes: `glucose.read`, `treatments.read`,
`devices.read`, `therapy.read`, `heartrate.read`, `stepcount.read`, `sleep.read`, `food.read`,
each also as `.readwrite`; `connectors.read`, `connectors.readwrite`, `alerts.read`,
`alerts.readwrite`, `alerts.acknowledge`, `reports.read`, `identity.read`,
`sharing.readwrite`, `settings.admin`. A `readwrite` scope includes `read`. `*` is full access;
do not request it for an app. The full list is in the V4 document's `oauth2` security scheme.

## Calling V4

```bash
curl -s "https://alice.nocturne.example.com/api/v4/glucose/sensor?limit=10" \
  -H "Authorization: Bearer $NOCTURNE_TOKEN"
```

- List responses are an envelope: `data` (the records) and `pagination` (`limit`, `offset`,
  `total`). Page with `?limit=` and `?offset=`.
- A glucose record has `mgdl` and `mmol`, a `timestamp` (ISO 8601) and `mills` (Unix
  milliseconds), `direction` and `trend`. Use the unit the person uses; do not convert by hand.
- Main record groups: `/api/v4/glucose/*` (sensor, meter, calibrations), `/api/v4/insulin/*`
  (boluses, temp basals, basal injections), `/api/v4/nutrition/carbs`, `/api/v4/observations/*`
  (notes, BG checks, device events), `/api/v4/device-status/*`, `/api/v4/profile`,
  `/api/v4/trackers`, `/api/v4/alert-rules`, `/api/v4/reports/custom`.
- `401`: the token is missing, wrong or expired. `403`: the token lacks the scope.

## Calling V1 to V3

These follow Nightscout. For example `GET /api/v1/entries.json?count=10`,
`GET /api/v1/treatments`, `GET /api/v1/status.json`, `GET /api/v3/entries`. Use them for tools
that already speak Nightscout. For new code, use V4.

## Workflow

1. Get the site address and the credential type from the person.
2. Fetch the OpenAPI document and find the endpoint for the task.
3. Make one read call and show its shape before you write a loop or a script.
4. For a write, show the request and ask for approval first.
