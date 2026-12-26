---
displayName: Real-time updates
standalone: true
---
How a client gets a new reading or an alert when it happens, with no polling.

Nocturne sends real-time events over SignalR hubs. The hubs are not HTTP operations, so they do not appear in the lists of this reference.

```callout info
The gateway of the Docker Compose bundle and of the Home Assistant app sends `/hubs` to the API, so a client outside the instance can connect to a hub. If the compose file of an instance is older than this route, a client outside must poll the API until the operator installs the compose file of the latest release. On an instance without this gateway, for example on Kubernetes, the operator must route `/hubs` to the API.
```

## Hubs

| Hub | Path | What it sends | Scope |
| --- | --- | --- | --- |
| Data | `/hubs/data` | Each record that is created, changed or deleted in the collections the connection subscribed to. | The scope of each collection it subscribes to (see [Collections](#collections)). `LoadRetro` needs `glucose.read`. |
| Alerts | `/hubs/alerts` | Alert events: `alert_dispatch`, `alert_resolved`, `alert_acknowledged`, `alert_snoozed`. | `alerts.read`. `Acknowledge` and `AcknowledgeAll` need `alerts.readwrite`. |
| Alarms | `/hubs/alarms` | Alarms in the Nightscout shape: `alarm`, `urgent_alarm`, `clear_alarm`, `announcement`, `notification`. A new announcement that a person records as a treatment is sent as `treatment_announcement`. | `glucose.read`. `Ack` and `AckFor` need `alerts.acknowledge`. `treatment_announcement` needs `treatments.read`. |
| Overview | `/hubs/overview` | A signal for each tenant that a caregiver follows, when that tenant has new data. | The session of a person whose account is on this server. An OAuth token, direct grant, api-secret, guest link, platform grant or a remote account's session is refused. |
| Home Assistant | `/hubs/home-assistant` | Glucose and alert events for the Home Assistant integration. | `alerts.read`. `Acknowledge` needs `alerts.readwrite` or `device.notify`. |
| Config | `/hubs/config` | Changes to connector configuration. | Full access: `*`. |

## Connect to the data hub

1. Connect with a SignalR client. Send an OAuth access token in the `Authorization` header, or in the `access_token` query parameter where the client cannot set a header. An API token is not read from `access_token`: send it in the next step.
2. Call `Authorize` with `{ token }`.
3. Call `Subscribe` with `{ collections }`. Use the names in [Collections](#collections). A collection is joined only if the credential has its scope. The response lists the collections that were joined.

A connection that does not call `Subscribe` receives no `create`, `update` or `delete` events.

## Collections

The Nightscout collections send records in the shape that Nightscout uses.

| Collection | What it carries | Scope |
| --- | --- | --- |
| `entries` | Glucose readings. | `glucose.read` |
| `treatments` | Treatments. | `treatments.read` |
| `devicestatus` | Device status records. | `devices.read` |
| `profiles` | Profiles. | `therapy.read` |
| `settings` | Settings documents. Each event carries the whole document, so it needs the administrator scope. | `settings.admin` |
| `food` | Food catalog entries. The name is singular, as in Nightscout. | `food.read` |

The v4 collections send records in the shape of the v4 API. Each event has a `recordType` field that names the type of the record. The type of a state span is `stateSpan`.

| Collection | What it carries | Scope |
| --- | --- | --- |
| `glucose` | Sensor readings, meter readings, blood glucose checks and calibrations. State spans: data exclusions. | `glucose.read` |
| `care` | Boluses, carbohydrate intakes, bolus calculations, basal injections, temporary basals and notes. State spans: overrides, temporary targets, exercise, illness, travel and motion. | `treatments.read` |
| `device` | Device events, and the snapshots of the APS, the pump and the uploader. State spans: pump mode and pump connectivity. | `devices.read` |
| `therapy` | State spans: profiles. Nocturne sends no event to this collection when a therapy setting changes. | `therapy.read` |

## Data events

| Event | When |
| --- | --- |
| `create` | A record was created. `doc` has the shape of its collection. |
| `update` | A record was changed. |
| `delete` | A record was deleted. |

## Good to know

- Call `Authorize` and `Subscribe` after each connect, and again after each reconnect.
- On the alerts hub and the alarms hub, call `Subscribe` to start to receive events.
- On the alerts hub, `AcknowledgeAll` takes the body of `POST /api/v4/alerts/acknowledge`: `{ acknowledgedBy, app, givenAt }`. Send `app` so that another app can tell who sent the answer. Send `givenAt` when the person gave the answer before you could send it. An alert that opened after `givenAt` stays open. An alert also stays open if a long gap in the data ended an earlier answer to it after `givenAt`. `Acknowledge` takes only a name, and answers every open alert.
- An acknowledgement on the Home Assistant hub has the app `home_assistant`.
- On the Home Assistant hub, `alert_dispatch` has a `kind` field: `excursion`, or `unevaluable` for a notice that a rule cannot run until it is edited. Such a notice has no glucose value, and only an instance that is a channel of the rule gets it. The alerts hub does not send notices.
- A legacy Nightscout client that uses Socket.IO does not connect to the hubs. The web app of the instance runs a bridge that gives such a client the Socket.IO events it expects.
- After a reconnect, read the records since the last one you have, so that nothing is missed.
