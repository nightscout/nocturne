---
name: nocturne-connect-data
description: Get readings and treatments into a Nocturne site. Use to set up a connector (Dexcom, Libre, CareLink, Tandem, Glooko, Tidepool and others) or an uploader app (Loop, AAPS, Trio, xDrip+).
license: AGPL-3.0
compatibility: Needs a browser signed in to the Nocturne site as its owner or a member who can change settings.
metadata:
  homepage: https://getnocturne.dev/docs/getting-started
  source: https://github.com/nightscout/nocturne/tree/main/skills
---

# Connecting data sources to Nocturne

Data reaches a Nocturne site in two ways:

- **Connectors**: Nocturne signs in to a vendor's cloud and fetches the data itself. The person
  enters the account details once.
- **Uploaders**: an app on a phone or computer sends data to the site through the
  Nightscout-compatible API (V1 to V3) or the V4 API, with an API token or OAuth.

All setup happens in the site, under **Site settings > Connectors & Apps**. The first-run setup
also offers the same choices as tiles.

## Rules for the agent

- The person types passwords and tokens into Nocturne or the app. Do not ask them to send a
  password or token to you, and do not put one in a command line or a file.
- Before a connector setup, check that the person has the account it needs (for a follower
  connector, the account the wearer shares with).
- Keep device alarms on. Data in Nocturne is a copy, and it can be late.

## 1. Find out where the data comes from

Ask which CGM, pump, and phone app the person uses, and whether a looping app (Loop, AAPS, Trio,
iAPS) already uploads to Nightscout. Then choose from the table.

| Source | Way in | What the person enters |
| --- | --- | --- |
| Dexcom (G6, G7, via Share) | Connector **Dexcom** | The Dexcom account used with the Share app, and the server region |
| FreeStyle Libre | Connector **LibreLinkUp** | The LibreLinkUp account, region, and the patient if the account follows more than one |
| Eversense | Connector **Eversense** (follower) | The account the wearer shares with |
| Medtronic (MiniMed, 780G) | Connector **Medtronic CareLink** | The CareLink account and country |
| Tandem (t:slim X2, Mobi) | Connector **Tandem Source** | The Tandem Source account and region |
| twiist | Connector **Twiist Insight** (follower) | The follower account |
| CamAPS FX or YpsoPump | Connector **Glooko** | The Glooko account that the CamAPS FX data goes to, and the server. See the limits below the table |
| mylife Cloud (ends 2026) | Connector **MyLife**, only to copy the history while mylife Cloud answers | The mylife account |
| Glooko (also Omnipod data) | Connector **Glooko** | The Glooko account and server |
| Tidepool | Connector **Tidepool** | The Tidepool account |
| Gluroo | Connector **Gluroo** | The Gluroo Global Connect secret |
| A Nightscout site | Connector **Nightscout** | The Nightscout URL and API secret. See the `nocturne-from-nightscout` skill. |
| Another Nocturne site | Connector **Nocturne Remote** | The other site's URL and an access token from it |
| MyFitnessPal (food) | Connector **MyFitnessPal** | The MyFitnessPal account |
| Google Health (steps, heart rate, weight, sleep) | Connector **Google Health** | Sign in with Google. See `/docs/data-sources/google-health` |
| Oura (sleep, heart rate, steps) | File import | An Oura data export. See `/docs/data-sources/oura` |
| Home Assistant | The Nocturne integration, `https://github.com/ryceg/nocturne-homeassistant` | Set up in Home Assistant. From version 2026.11: an administrator opens Settings, then Marketplace, accepts the warning the first time, selects "Add from link", pastes the repository in "GitHub link" and selects "Add", then opens its page and selects "Install", and again in the dialog. This needs a connected GitHub account; a free one is sufficient. The setup then opens by itself. If it does not, look in Settings, System, Repairs. HACS cannot be installed on that version. Up to version 2026.10: in HACS, the three dots, "Custom repositories", type Integration; then download it, restart Home Assistant, and add it in Settings, then Devices & services |
| Loop, AAPS, Trio, iAPS, xDrip+, xDrip4iOS, Zukka, Spike, Juggluco, Sugarmate, GlucoTracker | Uploader | The site address and an API token, or OAuth sign-in |

Paths are under `https://getnocturne.dev`. Omnipod has no account to sign in to; its data comes
through Glooko, a looping app or, except for Omnipod 5, Tidepool.

mylife Cloud ends on 31 December 2026 in Australia and Canada, and soon in other countries. CamAPS FX
data then comes through Glooko. Tell the person the limits before they rely on it: the data arrives
about 2 hours late, so alerts on it are late too, and it has no reservoir level or pump battery. For
sensor readings, turn on **Include CGM backfill** under **Advanced** in the Glooko connector. To save
older mylife history before the end, an owner of the site opens the mylife connector and uses **Fill
in missing history**.

## 2. Set up a connector

1. Open **Site settings > Connectors & Apps**, then add a connection and pick the service.
2. The person enters the account details in the form.
3. Switch the connection on. Nocturne then fetches by itself.
4. Check the connection's status after a few minutes (see step 4).

## 3. Set up an uploader app

The app needs two things: the **site address** and a **credential**.

- The site address is the site's own subdomain, for example `https://alice.nocturne.example.com`,
  not the base domain of the installation.
- Make one API token per app and phone. In **Site settings > Connectors & Apps**, in the
  **Connections** card, select **Add a connection**, then **An app on your phone or computer**,
  then **Create API token** under **Set up manually**. Name it after the app and the phone, for
  example `Loop on my phone`. Leave **Only last 24 hours** off. Nocturne shows the token one time.
- The token goes in the app's field for the Nightscout API secret or the access token. Nocturne
  accepts it in both.
- Narrow the permissions. The dialog starts with **All health data** at **Read & write**, which
  is more than Loop or AAPS needs. Set it to **No access**, then set the rows the app needs. The
  rows for Loop and for AAPS (NSClientV3) are at
  <https://getnocturne.dev/docs/connecting-apps/aid-app-keys>. For Trio, iAPS and xDrip+ that page
  says to keep **All health data** at **Read & write**.
- An AAPS phone that controls other AAPS phones also needs **Nightscout settings** at **Full
  access**. Give this only to that phone's token, because it shows the pairing keys.
- Never set **All permissions** on a token for an app.
- xDrip+ can sign in with OAuth instead: in xDrip+, **Settings > Cloud Upload > Nocturne**, enter
  the site address, then select **Connect to Nocturne**.

## 4. Check that data arrives

In **Site settings > Connectors & Apps**, each connection shows a status:

| Status | Meaning |
| --- | --- |
| Active | A record arrived in the last 15 minutes |
| Stopped | Nothing for 15 minutes from a source that sends all the time; check the app or phone |
| Quiet | Nothing for 15 minutes from a source that sends now and then; normal |
| Waiting for first use | The token or app has not reached Nocturne yet |
| Error | A connector reported an error; open it for the message |

For an app: **401** means a wrong, revoked or expired token. **403** means a missing permission;
make a new token, because Nocturne does not change an existing token's permissions. For anything
else, use the `nocturne-troubleshooting` skill.

## Writing your own uploader

Use OAuth (authorisation code with PKCE, or the device flow) rather than asking people to paste a
token. See the `nocturne-api` skill and <https://getnocturne.dev/docs/connecting-apps>.
