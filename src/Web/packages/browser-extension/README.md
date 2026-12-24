# @nocturne/browser-extension

Nocturne for Chrome and Firefox: the current glucose on the toolbar icon, the person's active
alerts and in-app notifications in a popup, and both as browser notifications. Alert rules run
on the site; the extension shows what the site sends to the person's account and never
evaluates an alert.

Published at the [Chrome Web Store](https://chromewebstore.google.com/detail/nocturne/hnjkbljghagjdimndibcmapgciakhmoh)
and [Firefox Add-ons](https://addons.mozilla.org/addon/nocturne-cgm/). The user guide is
[getnocturne.dev/docs/browser-extension](https://getnocturne.dev/docs/browser-extension).

One source builds both. `vite build --mode chrome` and `--mode firefox` set `__TARGET__`
(`src/lib/target.ts`) and write that browser's manifest (`manifest.ts`) into `dist/<target>/`.

## Building and loading it

```bash
pnpm --filter @nocturne/browser-extension run build          # dist/chrome and dist/firefox
pnpm --filter @nocturne/browser-extension run build:firefox  # one browser
pnpm --filter @nocturne/browser-extension run dev:chrome     # rebuilds dist/chrome on change
pnpm --filter @nocturne/browser-extension run check          # type check
pnpm --filter @nocturne/browser-extension run test           # node unit tests
pnpm --filter @nocturne/browser-extension run lint:firefox   # addons.mozilla.org's checks
```

The build needs the generated API client: run the API build once (`aspire start` or
`dotnet build src/API/Nocturne.API`) if `src/Web/packages/api-client/src/` is missing. Each
build first runs `svelte-kit sync` in the app, because the extension compiles app components
and the app's `tsconfig.json` extends what the sync writes.

- **Chrome:** open `chrome://extensions`, turn on Developer mode, choose **Load unpacked** and
  pick `dist/chrome`. After a rebuild, press the reload button on the extension's card.
- **Firefox:** run `pnpm run run:firefox`, which starts Firefox with the add-on installed and
  reloads it on a rebuild. Or open `about:debugging#/runtime/this-firefox`, choose **Load
  Temporary Add-on** and pick `dist/firefox/manifest.json`.

## Connecting a site

The options page opens on install. Type the site's address and press **Connect**. The
browser asks for permission to reach that host (`optional_host_permissions`; the pattern
names no port, which Firefox match patterns cannot hold), then the extension registers itself
as an OAuth client (RFC 7591) with the software id `com.nocturne.extension.<browser>`
(`KnownOAuthClients`), starts a device sign-in (RFC 8628) and opens the site's approval page
with the code filled in. It reuses its client id for a site it has registered on before,
because registration is rate limited.

The credential asks for `glucose.read`, `treatments.read`, `alerts.read` and `device.notify`
(`SCOPES` in `src/lib/session.ts`). With `device.notify` the server runs a notification action
only on an alert, so the extension dismisses other notifications through the archive endpoint
and opens the site's notifications page for their other actions. Tokens rotate on refresh,
under a lock shared by the popup, the options page and the background.

Against the local stack, use the gateway address of the dev tenant (`aspire describe` lists
it). The browser must trust its certificate, or the connection fails.

## Chrome and Firefox

|                       | Chrome                                | Firefox                                                      |
| --------------------- | ------------------------------------- | ------------------------------------------------------------ |
| Background            | Module service worker                 | Event page running the same module                           |
| Notification buttons  | Up to two, the notification's actions | None; the popup runs the actions                             |
| Alerts stay on screen | `requireInteraction`                  | Not offered, so not sent (Firefox refuses an unknown option) |
| Minimum version       | 120                                   | 140 (142 on Android)                                         |

`NOTIFICATION_FEATURES` in `src/lib/target.ts` holds the differences the code branches on.
Firefox structured-clones what an extension API is given, so a Svelte `$state` proxy passed to
`chrome.storage` fails there; pass the plain value.

## How it is put together

| Part                 | What it does                                                                                                                                              |
| -------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `src/background/`    | The background: the site's `/hubs/data` SignalR hub, the notifications, the toolbar icon. A one-minute alarm wakes it to reconnect and catch up.          |
| `src/popup/`         | The reading, active alerts (acknowledge) and notifications, read through the generated client.                                                            |
| `src/options/`       | Connecting the site and the settings for this browser.                                                                                                    |
| `src/lib/sveltekit/` | `$app/env`, `$app/paths` and `$app/state` for the app components the extension renders. `$app/paths` resolves an app route to its URL on the linked site. |
| `static/icons/`      | The toolbar and store icons, from the logomark in `packages/video`.                                                                                       |
| `tools/`             | `package` (store zips and the source package) and `verify-source` (rebuilds from the source package and compares).                                        |
| `store/`             | The store listings, the pictures and the publishing procedure (`PUBLISHING.md`).                                                                          |

The popup renders the app's own `NotificationItem`, and the extension runs a notification's
actions through the app's `notificationActionPlan`. The server says on each action what it opens, so
both hosts send an action to the same page or server call.
