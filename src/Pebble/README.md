# Nocturne for Pebble

A watchface that shows the current glucose, its trend and age, a three-hour graph, IOB and COB, and
alerts. It runs on every Pebble platform. Pebble Time 2 (`emery`, 200x228, colour, touch) is the
main target:

| Platform | Watches                   | Screen       |
| -------- | ------------------------- | ------------ |
| emery    | Pebble Time 2             | 200x228, colour |
| gabbro   | Pebble Round 2            | 260x260 round, colour |
| flint    | Pebble 2 Duo              | 144x168, black and white |
| basalt   | Pebble Time, Time Steel   | 144x168, colour |
| chalk    | Pebble Time Round         | 180x180 round, colour |
| diorite  | Pebble 2                  | 144x168, black and white |
| aplite   | Pebble, Pebble Steel      | 144x168, black and white |

The watch has no network, so the phone feeds it with AppMessages. Two feeders send the same
message:

- **Prelude** (Android) sends glucose and alerts over PebbleKit Android 2, as `Source = 2`. Prelude
  keeps the armed alarm; the watch's buzz is extra.
- **PebbleKit JS** (`src/pkjs`, in the Pebble phone app on Android and iOS) reads a Nocturne server's
  `GET /api/v4/summary`, as `Source = 1`. The person signs in with the OAuth device flow, from
  the settings page (see [Sign-in](#sign-in)) or with the code the watch shows. The client registers as the
  known client `dev.nocturne.pebble` (`KnownOAuthClients`) with `glucose.read treatments.read`.
  With alerts turned on it also reads the open alert (see [Alerts](#alerts)).
  `package.json` declares only `nocturne.run` for Internet access. The Pebble app asks the person
  the first time the face reaches any other server, and the request fails until they answer, so
  the feeder keeps retrying and shows "Cannot connect to Nocturne" meanwhile.

When both run, the watch keeps the newer reading.

The server and Prelude classify each reading against the person's thresholds and send the bounds.
The watch does not classify or convert. It formats nothing but the reading's age, which it measures
against its own clock with the stale window the feeder sends.

## Sign-in

**Sign in** on the settings page saves the server, starts the device flow and opens the server's
`/oauth/device` page in the browser with the code filled in. The settings page then waits for the
approval. It uses the browser because the Pebble app shows settings in a web view that does not turn
on passkeys, and some sign-in providers refuse web views.

The page and PebbleKit JS talk through the Pebble app's `Pebble.sendMessage`, `Pebble.openUrl` and
`configmessage` (`config-page.js`, `config-messages.js`). A Pebble app without them shows no button:
the person saves, then takes the code from the watch, or from the settings page opened again. The
watch hides the code while it has a fresh reading from Prelude.

## Alerts

The server's alert engine decides what is an alert, and Prelude runs the same rules on the phone. The
watch and PebbleKit JS judge no glucose. `alerts.js` reads the open alert from the summary (`alarm`,
with `alerts.read`): the most severe one that sounds now, of the warning and critical rules. One that
is acknowledged, snoozed or held back is silenced there, so it leaves the watch with the next poll.

- **Once.** The watch keeps one alert for each feeder. The server's is known again by the time it
  opened, also after a restart. The same name at the same or a lower level from the other feeder within
  10 minutes does not buzz again. A worse one, or another name, does, and so does Prelude when it
  repeats its own. When the most severe alert ends and another is still open, that one buzzes.
- **Not calm by mistake.** With each answer the phone says for how long the alerts are known. When that
  time is over, the footer says "Alerts not working", and an alert it still holds is "Last: ...". An
  alert known to be open goes before it. Each start of a feed gives two minutes for the first answer.
- **Delay.** PebbleKit JS polls each minute while alerts are on, so up to about a minute and a half
  after the server raises the alert, when the phone lets the script run on time.

How an alert of the server can reach a watch without Prelude:

| Way | Delay | With another watchface | iPhone |
| --- | --- | --- | --- |
| This face polls (built) | about 1 minute | no: the script runs only for the face on the watch | yes |
| A plugin that calls `Pebble.showNotification` at its refresh | the refresh interval | only a face that shows one of our values: [a plugin runs only while something reads from it](https://developer.repebble.com/guides/plugins/preview/) | yes |
| A timeline pin with a notification | as the script that inserts it | as that script | yes |
| A chat app that Nocturne sends alerts to (Telegram, Discord and others), which the Pebble app mirrors | seconds | yes | yes |

The last one needs nothing from this app, and is the one to name to a person who uses another
watchface.

## Plugin

`src/plugin` gives the values to other watchfaces, as the source `glucose/reading` of a
[Pebble plugin](https://developer.repebble.com/guides/plugins/preview/). `src/pkjs/values.js` is the
list: to add a value, add an entry there and its shapes to `pebble.plugin` in `package.json`, which a
test compares. The page for authors is `pebble-authors.svx` in the portal docs.

- **In this package, not on its own.** PebbleKit JS and the plugin of one package share `localStorage`,
  so one sign-in does for both. A package of its own would need a second sign-in, and a plugin has no
  timers to wait for the approval with.
- **Old values.** The Pebble app passes `validUntilMs` on and removes nothing itself (libpebble3
  `JsPlugin.kt`, mobile app 2.3.0). So a failed read is not an error: the plugin repeats the last answer
  while it holds, and then answers without the values, which clears them.
- **Who may read.** Nobody, until the person turns on **Share values with other watchfaces**. Then each
  reading app needs the permission `ReadGlucose`. Its kind is `write`, because the
  Pebble app grants a `read` permission without a question to an app that has no network access.
  `dangerous`, which asks also when the person chose never to be asked, would fit better. The SDK refuses
  it (pebble-tool 5.5.1). The setting is there because the Pebble app and its assistant
  Index read any plugin without the permission (libpebble3 `PluginClient.kt`, `PluginCaller.Host`).
- **Pebble app 2.1.0 or later.** Before it, one of the two scripts could overwrite the tokens that the
  other had just renewed, which ends the sign-in.
- **Bundling.** The SDK copies the plugin's script as it is, so `bundle.js` makes one file of the
  modules (`plugin.js`, not committed) before the build.
- **Prelude** cannot be a provider: the guide lists PebbleKit Android 2 plugins as future work.

## Steps and heart rate

Off until the person turns it on. The phone asks for the minutes after a stored position
(`HealthFrom`), the watch answers from Pebble Health's minute history, and the phone moves the
position once the server has them. `health.js` and `core/src/health.rs` say why each step is so.

- **One uploader.** Only PebbleKit JS sends the watch's own minutes. Prelude ignores the `Health` keys.
  It can upload what the Pebble app writes to Health Connect, which is another source, and the server
  shows one source a day (`HealthSourceOrder`).
- **Records.** `POST /api/v4/stepcount` and `/api/v4/heartrate`, one record a minute, data source
  `pebble`, identifier `steps:` or `heart:` and the Unix minute. The server replaces a record with the
  same source and identifier.
- **Two watches.** Each has its own position. Both send under the same source and identifiers, so a
  minute in which both were worn is one record, of the watch that sent it last.
- **Heart rate** comes as the watch measures it, about every 10 minutes at rest. The face does not ask
  for a faster rate.
- **Battery.** Every 15 minutes the watch reads its minute file once and sends at most about 300 bytes.
  The reading comes from flash, with no sensor. Next to a glucose message every 5 minutes this should
  not show, but only a measurement on a watch can say so (#5543).
- **Another watchface.** This works only while this face is on the watch: PebbleKit JS runs only then.
  A [background worker](https://developer.repebble.com/guides/events-and-services/background-worker/)
  can read health data but cannot use AppMessage, and a
  [plugin](https://developer.repebble.com/guides/plugins/preview/) has no source for it. With another
  watchface, the way is the Pebble app's own sync to Health Connect or Apple Health (#8260).

## Store

`store/LISTING.md` has the text of the Pebble store listing, and `store/PUBLISHING.md` the steps to
release a version and take the screenshots.

## Layout

```
package.json      Pebble manifest: UUID, platforms, message keys, permissions, companion app
wscript           SDK build: cargo per platform, linked with the SDK's app header and libpebble
watch/            Rust workspace (no_std)
  core/           face logic: message keys, state and persistence, layout, graph, arrows, text
  app/            the SDK binding: FFI, callbacks, drawing; a static library per platform
src/pkjs/         PebbleKit JS, see below
src/plugin/       the plugin: Nocturne's values for other watchfaces, see below
test/             node tests for src/pkjs; fixtures/ is shared with Prelude
build.sh          builds the .pbw inside the SDK image, and checks that the firmware can load it
store/            the store listing, its screenshots, and how to publish
Dockerfile        SDK and emulator image (the SDK does not run on Windows)
```

`src/pkjs` has one module for each thing it hides:

| Module | What it knows |
| ------ | ------------- |
| `contract.json`, `wire.js` | The message to the watch: the one definition of keys, enums and sizes |
| `nocturne.js`, `http.js` | The server: registration, tokens and their refresh, the endpoints |
| `sign-in.js` | The device flow, from asking for a code to the answer |
| `reading.js` | When to read the summary, and in which unit |
| `alerts.js` | The server's open alert as the message for the watch |
| `summary.js`, `models.js` | The summary as the message for the watch |
| `outbox.js` | One message in flight, merged and sent again |
| `health.js` | Which minutes the server has, and the records for the next ones |
| `settings.js`, `config*.js` | The saved settings and their page |
| `feeder.js` | Which of sign-in and reading runs, and what the watch and the page hear of it |

Two things the Pebble app offers are done by hand here:

- **`Pebble.secureStorage`** is private to a plugin: PebbleKit JS cannot read it. The tokens stay in
  `localStorage`, which only this app's own scripts can read.
- **`Pebble.oauth`** signs in through a connector registered with the Pebble app store, for one
  provider with one address. Each Nocturne server has its own address.

(The [plugin guide](https://developer.repebble.com/guides/plugins/preview/), read for version 2.3.0
of the Pebble app.)

## Build and test

```bash
# Rust: logic tests on the host, lints for the watch target
cd src/Pebble/watch
cargo test -p nocturne-pebble-core
cargo clippy -p nocturne-pebble-core --all-targets
cargo clippy -p nocturne-pebble --target thumbv7m-none-eabi --release --features color,round
cargo clippy -p nocturne-pebble --target thumbv7m-none-eabi --release --features aplite

# PebbleKit JS
cd src/Pebble && npm test

# The .pbw, for every platform
cd src/Pebble
docker build -t nocturne-pebble-sdk .
docker run --rm -v "$PWD:/app" nocturne-pebble-sdk ./build.sh   # build/app.pbw

# Install on a watch through the phone app's developer connection
pebble install --phone <phone-ip> build/app.pbw
```

`.github/workflows/pebble.yml` runs all of this when `src/Pebble` changes, and keeps the `.pbw`.

The wscript runs `cargo build --release --target thumbv7m-none-eabi` once per platform, with the
`color`, `round` and `aplite` features from the platform's `PBL_COLOR`, `PBL_ROUND` and
`PBL_PLATFORM_APLITE` defines, and links the static library like the SDK's own C objects.

### Constraints

- **Position independence.** The firmware loads an app anywhere and relocates only absolute words
  (`R_ARM_ABS32`) and the GOT. `watch/.cargo/config.toml` builds with `-C relocation-model=pie`, so
  no code holds an absolute address in a `MOVW`/`MOVT` pair. `build.sh` fails on one.
- **Stack.** The older firmware (basalt, chalk, diorite) gives an app 2 KB of stack, and the
  firmware's text layout runs on it. `main` keeps a small frame, and each part of the face draws in
  its own frame. An overflow there shows as a frozen emulator, not as an app crash.
- **No formatting machinery.** `core::fmt` costs kilobytes and stack; text is built in fixed
  buffers (`core::text::Text`).
- **No panics in practice.** The panic handler traps (`udf`), and the crate denies `unwrap`,
  `expect`, `panic` and slice indexing.

## Wire contract

`src/pkjs/contract.json` defines the keys, the enums, the sizes of the texts and the times. PebbleKit
JS reads it. The tests hold `package.json`, the watch's Rust (`contract.rs`) and the keys and directions
of this table to it, and Prelude tests its Kotlin against a copy. To change the message, change that
file first. The numbers in the last column are for reading: the file is what counts.

Every value is a uint unless shown otherwise.

| Key | Name        | Direction    | Value |
| --- | ----------- | ------------ | ----- |
| 10000 | JsReady   | phone > watch | PebbleKit JS has started |
| 10001 | Refresh   | watch > phone | Send the current data now. The watch sends it on start, when the phone link comes back, and on `JsReady` |
| 10002 | Source    | phone > watch | `0` none, `1` Nocturne (PebbleKit JS), `2` Prelude |
| 10003 | ReadingTime | phone > watch | Unix seconds of the reading. A message without it carries no reading. An older reading than the one held is ignored, and one more than 5 minutes ahead of the watch clock is refused: the footer then says "Watch clock is behind" until a reading is accepted |
| 10004 | ValueText | phone > watch | cstring, the value in the reader's units ("6.4", "117") |
| 10005 | DeltaText | phone > watch | cstring, signed change ("+0.2", "-4"), or empty |
| 10006 | Trend     | phone > watch | `0` none, `1` TripleUp, `2` DoubleUp, `3` SingleUp, `4` FortyFiveUp, `5` Flat, `6` FortyFiveDown, `7` SingleDown, `8` DoubleDown, `9` TripleDown |
| 10007 | Status    | phone > watch | `0` unknown, `1` UrgentLow, `2` Low, `3` InRange, `4` High, `5` UrgentHigh |
| 10008 | StaleAfter | phone > watch | Seconds after which the reading is stale (default 720) |
| 10009 | Graph     | phone > watch | bytes, up to 36: one per five-minute slot, oldest first, the last at GraphEnd. mg/dL halved (1..255 is 2..510 mg/dL); 0 is no reading. The watch moves the slots left as GraphEnd ages |
| 10010 | GraphEnd  | phone > watch | Unix seconds of the last slot |
| 10011 | RangeLow  | phone > watch | mg/dL, the low bound; 0 draws no target band |
| 10012 | RangeHigh | phone > watch | mg/dL, the high bound |
| 10013 | LoopText  | phone > watch | cstring, IOB and COB ("IOB 1.35U  COB 18g"), or empty. Hidden while the reading is stale |
| 10014 | AlertLevel | phone > watch | `0` none (clears), `1` info, `2` warning (double pulse, not in Quiet Time), `3` urgent (long pattern). In a message with `Source = 1` it is the server's alert, which stays until it is cleared. Without a `Source` it is Prelude's, which the footer shows for 10 minutes |
| 10015 | AlertText | phone > watch | cstring, the alert's title |
| 10016 | AuthCode  | phone > watch | cstring, the device sign-in code; empty ends the sign-in screen. PebbleKit JS repeats the empty code with every reading. The code does not cover a fresh reading from another feeder |
| 10017 | AuthUrl   | phone > watch | cstring, where to enter it, without the scheme; up to 95 bytes |
| 10018 | Notice    | phone > watch | cstring, why there is no reading or it is not updating; empty clears it |
| 10019 | ServerUrl | settings only | The Nocturne server (Clay) |
| 10020 | Units     | settings only | `Server`, `Mmol` or `MgDl` |
| 10021 | SignOut   | settings only | Sign out when the settings are saved |
| 10022 | Forget    | phone > watch | A Source: drop the held reading and graph if that feeder sent them; one another feeder sent stays. It also drops that feeder's alert. Every feeder should send its own Source on a sign-out or a new server, or the old account's reading stays on the face. PebbleKit JS sends it |
| 10023 | SendHealth | settings only | Send steps and heart rate to the server |
| 10024 | HealthFrom | phone > watch | Unix seconds: send the health minutes from here on |
| 10025 | HealthStart | watch > phone | Unix seconds of the first minute in the two byte arrays |
| 10026 | HealthEnd | watch > phone | Unix seconds to ask from next: the end of what this answer covers |
| 10027 | HealthSteps | watch > phone | bytes, up to 120: the steps of each minute; 255 is a minute without data |
| 10028 | HealthHeart | watch > phone | bytes, up to 120: the heart rate of each minute; 0 is no reading |
| 10029 | HealthAccess | watch > phone | `0` allowed, `1` refused by the person, `2` the watch has no health data. No answer: the read failed |
| 10030 | ShowAlerts | settings only | Show the server's alerts on the watch |
| 10031 | AlertTime | phone > watch | Unix seconds at which the server's alert opened. The same one again does not buzz |
| 10032 | AlertsFor | phone > watch | For how many seconds the server's alerts are known from now; `0` when it sends none. After that the face says "Alerts not working" |
| 10033 | ShareValues | settings only | Give the values to other watchfaces through the plugin |

The watch persists the last reading and graph, so the face shows them, aged, after a restart.

## Prelude

Prelude's `:wear:pebble` module (its ADR 0015) sends the keys above to this app's UUID
(`c5fbc65a-3b95-4314-9b5c-65f8aac00b65`) with `Source = 2`, on each new reading and in answer to
`Refresh` and to the face opening. `Status` is the band Prelude's other surfaces draw (the reading's
server category, else Prelude's fixed bands), `RangeLow` and `RangeHigh` are its chart's target
band, and its stale window gives `StaleAfter`. `LoopText` carries IOB and COB from a fresh forecast.
Warning and urgent alerts map to `AlertLevel`. Prelude sends no info alerts and never clears one, so
an alert leaves the footer when it lapses, ten minutes after it arrived. It is not
confirmed that Prelude sends `Forget`; if it does not, its last reading stays on the face after
a sign-out there, and its alert until it lapses. Change the contract on both sides at once.

## Why not the Rust SDK

The generated Nocturne Rust SDK is an HTTP client (reqwest, tokio). The watch has no network and no
allocator, and the phone side of a Pebble app is JavaScript (PebbleKit JS) or Kotlin (Prelude). The
watch code is Rust, and it speaks the AppMessage contract above, not HTTP.
