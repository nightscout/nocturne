# Store listings

The text and answers to enter in the Chrome Web Store developer dashboard and on
addons.mozilla.org (AMO). The pictures are in `images/`.

## Shared text

**Name:** Nocturne

**Short description** (the manifest `description`; the Chrome Web Store shows it, 132
characters at most):

> Your current glucose on the toolbar, with your Nocturne alerts and notifications.

**Long description:**

> Nocturne shows the glucose, alerts and notifications from your own Nocturne site in your
> browser.
>
> - The toolbar icon shows your current glucose in the color of its range.
> - Select the icon to see the reading with its trend, insulin on board and carbs on board,
>   your active alerts, and your notifications.
> - When an alert starts on your site, it shows as a browser notification. Acknowledge or
>   mute it from the extension.
> - Other Nocturne notifications, such as system messages, show as browser notifications too.
>   You can turn each kind off.
>
> To connect, type the address of your Nocturne site and approve the short code on the site.
> You do not type a password into the extension. The extension gets read access to your
> glucose, treatments and alerts, and permission to acknowledge an alert. It cannot change
> your data or your alert rules.
>
> Alert rules run on your Nocturne site, not in the extension. If the browser is closed, the
> extension shows nothing. Do not use it as your only alarm.
>
> The extension sends data only to the site that you connect. It has no analytics and no
> tracking.
>
> Nocturne is free, open-source software from the Nightscout Foundation:
> https://github.com/nightscout/nocturne

**Homepage:** https://getnocturne.dev/docs/browser-extension

**Support:** https://github.com/nightscout/nocturne/issues

**Privacy policy:** https://getnocturne.dev/docs/browser-extension-privacy

## Chrome Web Store

Upload `artifacts/nocturne-chrome-<version>.zip`.

### Store listing

| Field                | Value                                                                 |
| -------------------- | --------------------------------------------------------------------- |
| Category             | Lifestyle, or Productivity if the dashboard has no better fit         |
| Language             | English (United States)                                               |
| Store icon (128x128) | `static/icons/icon-128.png`                                           |
| Screenshots          | `images/screenshot-popup.png`, `images/screenshot-options-chrome.png` |
| Small promo tile     | `images/promo-small.png`                                              |
| Official URL         | getnocturne.dev, once the domain is verified in Search Console        |
| Homepage URL         | https://getnocturne.dev/docs/browser-extension                        |
| Support URL          | https://github.com/nightscout/nocturne/issues                         |
| Mature content       | No                                                                    |

### Privacy practices

**Single purpose:**

> Shows the person's glucose, alerts and notifications from the Nocturne site that they
> connect, on the toolbar and as browser notifications.

**Permission justifications:**

| Permission                                                                 | Justification                                                                                                                                                                                                                                                                         |
| -------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `storage`                                                                  | Keeps the address of the connected Nocturne site, its sign-in tokens, the display settings that the site sends, and the person's three notification and toolbar settings.                                                                                                             |
| `alarms`                                                                   | Wakes the background service worker once a minute to reconnect to the site and get the notifications and alerts that it missed.                                                                                                                                                       |
| `notifications`                                                            | Shows the alerts and notifications from the person's Nocturne site as browser notifications, with buttons to acknowledge an alert.                                                                                                                                                    |
| Host permission (`optional_host_permissions`: `https://*/*`, `http://*/*`) | Each person hosts their own Nocturne site, at an address that is different for each person. The extension asks for access to one site, the one that the person types, when they connect it. It gets no access to any other site. `http://` is for a site on the person's own network. |
| Remote code                                                                | No. All code is in the package.                                                                                                                                                                                                                                                       |

**Data usage:** select these types of data:

- **Health information:** glucose readings, treatments and alerts, read from the person's own
  Nocturne site to show them.
- **Authentication information:** the OAuth tokens for the person's own Nocturne site.

Select all three certifications: the data is not sold or transferred to third parties, it
is not used for purposes not related to the single purpose, and it is not used to decide
creditworthiness or for lending.

**Privacy policy URL:** https://getnocturne.dev/docs/browser-extension-privacy

### Test instructions (Chrome Web Store)

> The extension needs a Nocturne site and an account on it.
>
> Site: <reviewer site address>
> Account: <reviewer sign-in>
>
> 1. After the installation, the settings page opens. Type the site address and select
>    Connect, then allow access to the site.
> 2. A tab of the site opens with a code. Sign in, then select Continue and Approve.
> 3. The toolbar icon shows the glucose. Select it to see the popup.
> 4. On the settings page, select "Show a test notification" to see a notification.

## addons.mozilla.org

Upload `artifacts/nocturne-firefox-<version>.zip` and, when AMO asks for the source code,
`artifacts/nocturne-source-<version>.zip`. Select **Firefox** only (not Firefox for Android). The manifest names a Firefox for Android
version because the linter asks for one, so AMO can select Firefox for Android for you: clear
it.

### Listing

| Field          | Value                                                                                                                                                                                                                     |
| -------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Add-on URL     | `nocturne`                                                                                                                                                                                                                |
| Summary        | (250 characters at most) Your current glucose on the toolbar, with the alerts and notifications from your own Nocturne site as Firefox notifications. Connect with a short code. The add-on sends data only to your site. |
| Description    | The long description above                                                                                                                                                                                                |
| Categories     | Alerts & Updates                                                                                                                                                                                                          |
| Tags           | diabetes, glucose, cgm, nightscout, health                                                                                                                                                                                |
| Support site   | https://github.com/nightscout/nocturne/issues                                                                                                                                                                             |
| Homepage       | https://getnocturne.dev/docs/browser-extension                                                                                                                                                                            |
| License        | GNU Affero General Public License v3.0                                                                                                                                                                                    |
| Privacy policy | The text of https://getnocturne.dev/docs/browser-extension-privacy                                                                                                                                                        |
| Icon           | `static/icons/icon-128.png`                                                                                                                                                                                               |
| Screenshots    | `images/screenshot-popup.png`, `images/screenshot-options-firefox.png`                                                                                                                                                    |

### Data collection

The manifest declares `data_collection_permissions.required: ["authenticationInfo",
"healthInfo"]`. Firefox shows these to the person when they install the add-on. The add-on
sends the OAuth tokens (authentication information) and the alert actions that the person
starts (health information) to the Nocturne site that the person connects, and to no other
place.

### Notes to reviewer (AMO)

> Source code: the uploaded source package builds the add-on. Its README.md has the steps:
>
>     pnpm install --frozen-lockfile --filter "@nocturne/browser-extension..."
>     pnpm --filter @nocturne/browser-extension run build:firefox
>
> The output, packages/browser-extension/dist/firefox, is the same, byte for byte, as the
> submitted add-on. It needs Node.js 24.22.1 or later and pnpm 11.
>
> packages/api-client/src is generated from the Nocturne API's OpenAPI document (included as
> openapi.json) by the .NET build of the API, so it is included as generated.
>
> The add-on connects to a Nocturne site that the user hosts. It asks for the host permission
> of that one site at run time, from optional_host_permissions.
>
> Test site: <reviewer site address>
> Test account: <reviewer sign-in>
> After the installation, the settings page opens. Type the site address, select Connect, then
> approve the code in the tab that opens.
