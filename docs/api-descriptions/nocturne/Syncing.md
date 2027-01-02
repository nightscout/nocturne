---
standalone: true
---
How Nocturne ingests data from connectors, how it resumes where it left off, and why re-syncing the same data never creates duplicates.

## How connectors sync

Each connector (Nightscout, Dexcom, Glooko, …) runs as a per-tenant background service. The poller wakes on the tenant's configured interval (and, for Nightscout, immediately on real-time socket events from the upstream instance) and pulls any new data since it last ran. There is no stored cursor — Nocturne derives the resume point from the **latest record already stored** for each data type.

## Per-type catch-up cursors

A connection carries several independent streams — glucose, treatments (boluses/carbs/manual BG), device status, activity — and each resumes from **its own** latest record, not a single shared cursor. This matters because one stream can legitimately lag another: a closed-loop user produces a glucose reading every 5 minutes but may bolus only a few times a day. Tying every stream to the glucose cursor would strand the slower streams permanently once glucose caught up.

- On a normal background sync each enabled type fetches from `latest_stored_record − 5min` (a small overlap absorbs clock drift).
- A source can receive a reading behind a newer one: a phone fills the gap after a signal loss, or a tracker uploads a night hours after it ended. The resume point has then passed it, so some connectors also re-read recent data. A late glucose reading is stored only where none is held, and never counts as the current one for an alert.
  - Dexcom Share: the last 24 hours, once an hour. A gap from before Nocturne first read this account stays.
  - LibreLinkUp: its whole graph, on every sync. A gap from before Nocturne first read this person stays.
  - Tidepool: the last 30 days, every three hours, and its sensor glucose once a day.
  - Google Health: the last two days. Nights, food and fluids on every sync; steps, heart rate and weight once an hour.
- Tandem: when the pump's clock was set after the last sync, the days it was off the time zone are read again and the stored records move to their true time. When the clock was set for a trip that the time zone does not know of, the days stored before the day of that set stay as they are. The day of the set can be off until the clock is set back.
- When a type has **no** data yet, it performs an initial backfill over a bounded window (currently 6 months) so a new connection fills in recent history.
- Profiles and food are small and fetched in full on every sync rather than windowed.
- Glooko has no per-type resume point, because Glooko itself receives pump data in batches days after the fact. A scheduled sync reads the last day. Every three hours it re-reads a fixed lookback (`lookbackDays`, default 10), and once a day it walks the full 6-month window so anything that arrived late still lands; a walk that fails is retried after an hour, not on the next cycle. A manual sync (range or no range) is unaffected, and so is the SSV2 cursor mode, except for its pump modes, which have no cursor and follow the same schedule.

## Resilient ingestion

Real-world uploader payloads are messy: numeric fields arrive as JSON strings (`"insulin":"1.5"`), booleans as `"true"`/`1`, direction as an integer. Connector deserialization tolerates these variants so one oddly-typed record can't throw and abort an entire page — which would otherwise drop a whole stream's backfill while a sibling stream (e.g. glucose) succeeded.

## Re-syncing and cursor reset

Two endpoints force data in on demand, both reusing the stored connector credentials:

- **Manual sync** — `POST /api/v4/services/connectors/{id}/sync` with a `SyncRequest`. Supplying `to` switches the connector into *explicit-range* mode: it fetches exactly `from`…`to` for the requested `dataTypes`, bypassing the catch-up cursors. With no `from` it reads from the connector's beginning, as far back as the source serves, as a cursor reset with no `from` does. Use this to backfill a specific window of a specific type (e.g. treatments only) without re-pulling everything.
- **Cursor reset (single tenant)** — `POST /api/v4/services/connectors/{id}/reset-cursor`. Re-pulls history (all types, or a subset) from the beginning, or from an optional `from`. Use this after fixing a connector bug to push corrected data to a tenant. This runs **synchronously**: a full-history re-pull (glucose can be tens of thousands of records) is a multi-minute request, so it may approach or exceed reverse-proxy / browser timeouts on data-heavy tenants — scope it with `from` / `dataTypes` when you can.
- **Cursor reset (cross-tenant, platform admin)** — `POST /api/v4/admin/connectors/{tenantId}/reset-cursors`. Resets *every* connector configured on a target tenant. Because the fan-out can run for minutes, this is **asynchronous**: it returns `202 Accepted` with a job id immediately, then you poll `GET /api/v4/admin/connectors/jobs/{jobId}` for per-connector progress (and `POST …/jobs/{jobId}/cancel` to stop it). The job outlives the request that started it, so it is not affected by proxy timeouts, and it continues after a restart of the API. A second reset of the same tenant waits for the first.

All are safe to re-run because of idempotency, below.

## Idempotency

How Nocturne guarantees that writing the same record twice never creates a duplicate — and why there are two separate keys for it.

Diabetes data is written by two very different kinds of client, and **both retry**. A phone app may resend a `POST` after a flaky network; a background connector re-fetches overlapping time windows on every sync. To make writes safe to repeat, most V4 records carry an idempotency key (calibrations, meter glucose and bolus calculations do not, and always insert) and the database enforces uniqueness on it. Which key is used depends on **who is writing**.

### Two channels

| Channel | Key | Who sets it | Why |
| --- | --- | --- | --- |
| **API clients** (apps, uploaders) | `syncIdentifier` | The client | The client owns a stable per-record ID and sends it with every write. |
| **Connectors** (Glooko, Dexcom, …) | `legacyId` | Nocturne | The upstream source exposes no stable per-record ID, so a deterministic hash of the record's content is derived. |

A given record normally carries **one** of these keys, not both.

#### `syncIdentifier` — client-owned

Clients that integrate over the REST API supply their own stable identifier on each write, scoped by `dataSource`. On create, if a record with the same `(dataSource, syncIdentifier)` already exists, the endpoint updates that record in place — an idempotent upsert — instead of inserting a duplicate. Enforced by a unique index on `(tenant_id, data_source, sync_identifier)`.

Use this when **you** control the writer and can guarantee a stable ID that survives retries.

A pump and an app can both report the same bolus or carbs. Nocturne links the two records and lists one. The other is a hidden copy: it counts in no total, chart or list.

Nocturne took these for the same dose. That is a guess from the time and the amount. The records are usually from different sources and:

- up to 10 minutes apart, with equal amounts, or
- up to 30 seconds apart, with amounts that differ by at most 0.05 U or 1 g.

Some sources hold one entry twice, so a hidden copy can have the same `dataSource` as the listed record. A record that a person changed can keep its copies, so the amounts can differ more. Read the `amount` of each copy.

Two doses given close together can look like one. If they were two, the total is too low by the hidden one.

To learn what a listed record stands for, add `includeCopies=true` to `GET /api/v4/insulin/boluses` or `GET /api/v4/nutrition/carbs`, or to the read of one record by its ID. The records, pages, filters and totals stay the same. Each record then has:

- `hiddenCopies`: the records hidden behind it, oldest first, each with its `id`, `dataSource`, `app`, `timestamp`, `mills` and `amount` (units of insulin, or grams). The list is empty when there is none. A copy can lie outside `from` and `to`.
- `shownAsId`: only on a record that is itself a hidden copy, which you can read by its ID. It is the ID of the record that is listed in its place.

A deleted or withdrawn record is not named. A credential limited to the last 24 hours is not told of an older record. A public share link gets neither field. Without `includeCopies` both fields are absent.

To delete by key:

- `DELETE .../by-sync-id` deletes the dose: your record and every copy of it from other sources.
- `DELETE .../by-sync-id/own` withdraws only your record. A copy from another source stays and counts. Boluses and carb intakes have this operation. Basal injections have it too, but two reports of one basal injection are not linked: both are listed until you withdraw yours. Use it when your app replaces its own provisional record with the one from the pump.

After either one, a create with the same key does not bring the record back.

#### `legacyId` — content-derived

Connectors pull from upstream platforms that rarely expose a stable per-record ID — Glooko's graph series, for example, are just timestamped points. Rather than a source ID, the connector derives a deterministic fingerprint from the record's own immutable content (event type + timestamp + salient fields). Re-syncing the same window regenerates an identical `legacyId`, so the second write is recognised as a duplicate. Enforced by a unique index on `(tenant_id, legacy_id)`.

`legacyId` also doubles as migration traceability: it ties a V4 record back to the original Nightscout/Mongo document it was decomposed from.

### Guidance for writers

- **Building a client or uploader?** Always send `dataSource` + `syncIdentifier`, and reuse the same `syncIdentifier` when retrying the same logical record.
- **Building a connector?** Derive a stable `legacyId` from immutable content. The repository bulk-create paths dedupe on it automatically.

> **Footgun:** The two keys are not interchangeable per record type. A writer that populates `legacyId` but is backed by a repository that only dedupes on `syncIdentifier` (or vice-versa) will insert duplicates — or hit a unique-constraint violation on the next retry. When adding a new record type, make sure its repository honours **both** keys.
