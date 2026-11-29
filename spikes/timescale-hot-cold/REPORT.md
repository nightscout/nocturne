# Spike: hot Postgres table + cold compressed Timescale table (nocturne-cloud-owned)

Spike, not for merge. It follows `spikes/timescale-view-isolation/REPORT.md` (the previous spike) and
reuses its results instead of repeating them. Local Docker only, one container capped at 4 GB
(`postgres:17.6` + Timescale's Debian package, as the previous spike requires; PostgreSQL 17.12,
TimescaleDB 2.32.1; `shared_buffers` 512MB, `work_mem` 16MB). Synthetic data only: 36 tenants,
2.18M `sensor_glucose` rows growing to 2.39M over 20 simulated days, and 403k `aps_snapshots`-shaped
rows. No production data was read or copied. Scripts and raw output are next to this file
(`*.sql`, `results/`).

## Summary

**Verdict: go with conditions. If nocturne-cloud tiers data, use this design. On cost alone it does
not pay yet, so add a Hetzner Volume first and build this when disk, backup or restore size becomes
the limit, not euros.**

The design works: writes, dedup, edits, reads, isolation and nocturne's migrations all work against
it. It needs almost no change upstream. The hot table stays exactly as nocturne owns it, so the
previous spike's collisions disappear: RLS reconciler, `VerifyRlsAsync`, `CONCURRENTLY`, unique
dedup keys, timestamp moves. The money is small: 5–17 EUR a month of Volume by month 12–24.

- **Saving and projection** (`14_projection.py`): tiering `sensor_glucose` and `aps_snapshots`
  (both measured here) brings the 80 GB database to about **50 GB** at once, and to 131–152 GB at 12
  months and 212–253 GB at 24 months, against 226–262 / 372–445 GB without tiering. Tiering all five
  large tables (three ratios assumed) gives 34–36 GB now and 127–153 GB at 24 months. At 0.057 EUR
  per GB-month that saves 5.4–9.6 EUR a month at 12 months, 9–17 EUR at 24 months, and **135–237 EUR
  in total over 24 months**. At 0.45 GB a day with 45 GB free, the disk is full in about 100 days
  without tiering, about 300 days with glucose and aps tiered, and about 600 days with all five.
- **Compression:** cold `sensor_glucose` takes 62–68 bytes a row, against 705 for today's table with
  its 14 indexes, so **about 10x**. Cold `aps_snapshots` takes 552 bytes a row against 2,514, so
  **4.6x** (synthetic JSON with noisy prediction curves; real curves are smoother and should do
  better).
- **Upstream changes** (the smallest set; each is correct on plain PostgreSQL):
  1. **Give every latest-value read a time bound** (already item 6 in the previous spike). An
     unbounded `ORDER BY timestamp DESC LIMIT 1` through the union takes 172 ms; with a 1-day bound it
     takes 0.03 ms, the same as today.
  2. **A guard test naming the tiered tables.** It fails a migration that changes a column type on
     one (startup fails: cold refuses the change while it holds compressed chunks) or runs a data
     migration (`UPDATE`/`DELETE`) on one (it silently misses cold rows). Either way the author works
     it out with the cloud before merge.
  3. *Optional:* bound the dedup lookups (`GoverningRowsBySyncKeyAsync`, the legacy-id lookups) to the
     batch's time range ± 1 day. A 50k-row import's lookup goes from 1.2–1.6 s to 0.47 s, and a
     500-row batch from 45 ms to 2.5 ms (today: 0.14 s and 5 ms).

  No migration hook is needed (event triggers do it, see Q5). `ConcurrentIndexBuilder`, the RLS
  reconciler, `VerifyRlsAsync`, the unique keys, the sync upsert and the EF mapping need no change.
- **nocturne-cloud components:** the image and restore-drill changes from the previous spike; role
  `cloud_tiering`; schemas `cold`, `tiering`, `tenant_views`; `tiering.rebuild` (the union view and
  its INSTEAD OF trigger); `tiering.sync_columns` plus two event triggers (migrations); the daily
  mover job (move, compress, REINDEX the chunks it touched, VACUUM hot); a nightly REINDEX of the cold
  chunks; an integrity check for keys held in both tiers; the one-time cutover; revoking
  `nocturne_app`'s grants on the hot table; the TSL notice.
- **Biggest risks:**
  1. **Bulk writes are about 8x slower** because the INSTEAD OF trigger fires once per row. A
     whole-source soft delete of 110k readings takes 41 s, against 4.9 s today. The same change
     written set-based on cold takes 4.6 s. A source delete ten times larger would take minutes.
  2. **Migration coupling.** A data migration on a tiered table silently skips cold. A column type
     change, even widening a varchar, needs every cold chunk decompressed (61 s per 2M rows here, and
     disk equal to the uncompressed size). The event triggers run cloud code inside nocturne's
     migration transaction, so a bug in them fails nocturne's startup.
  3. **Bloat that VACUUM does not return.** A rolled-back migration that decompressed cold left 902 MB
     where 134 MB belonged. Only REINDEX of the chunks returned it (0.26 s).
  4. **Unbounded and deep reads get slower:** latest value 172 ms vs 0.03 ms, a v3 history page from
     200 days back 41 ms vs 0.09 ms, a full export 2.2x.
  5. **Backups**, as in the previous spike: the image, `timescaledb_pre_restore`, and row-count checks
     in the drill.

## The design as built (`01_schema.sql`, `03_tiering.sql`)

- **Hot:** `public.sensor_glucose`, unchanged. RLS, FORCE RLS, both policies, `PK (id)`, the 14
  model indexes including the two partial unique dedup keys, and the FKs. nocturne's EF owns it.
- **Cold:** `cold.sensor_glucose`, owned by `cloud_tiering` (NOLOGIN, not superuser, not BYPASSRLS).
  Same columns in the same order, 30-day chunks, columnstore `segmentby tenant_id`, `orderby timestamp
  DESC`. No RLS and no unique index, so nothing depends on `deleted_at` and soft deletes work.
  B-trees on `(tenant_id, timestamp)`, `(tenant_id, legacy_id)`, `(tenant_id, data_source,
  sync_identifier)`, `(id)` and `(tenant_id, sys_updated_at, id)`, which Timescale turns into
  bloom/minmax sparse indexes on compressed batches. The FKs to `tenants` (CASCADE) and
  `patient_devices` (SET NULL) are kept, so deleting a tenant also deletes its cold rows.
- **Read path:** `tenant_views.sensor_glucose`, a `security_barrier` view: `SELECT … FROM
  public.sensor_glucose UNION ALL SELECT … FROM cold.sensor_glucose WHERE <tenant InitPlan> AND
  <share/clamp predicate>`. It is first on `nocturne_app`'s `search_path`, so the unqualified SQL that
  nocturne emits reads and writes it. The view's owner is `cloud_tiering`, so the hot branch is still
  under RLS (FORCE RLS, no bypass), and the cold branch carries the policies written out, with the
  tenant as an InitPlan (previous spike, `11_pushdown.sql`).
- **Writes:** `tiering.sensor_glucose_rw()`, an INSTEAD OF INSERT/UPDATE/DELETE trigger, SECURITY
  DEFINER as `cloud_tiering`:
  - Inserts go to hot, where RLS `WITH CHECK` refuses another tenant with 42501, as today.
  - Updates and deletes try hot by `id`, then cold by `(tenant_id, id, timestamp)` from `OLD`, which
    prunes to one chunk.
  - An update that moves a cold row's `timestamp` moves the row back to hot. Timescale does not move
    rows between chunks, so this also settles the previous spike's sync-upsert problem.
  - Writes landing in cold check the tenant themselves (42501).
  - The trigger lifts Timescale's per-transaction decompression guard for itself, since it always
    has the tenant as a value.
  - The view copies the hot table's column defaults, so `INSERT … RETURNING sys_created_at` works.
- **`nocturne_app` holds no grant on the hot table** (`10d_fail_closed.txt`). The view reaches it as
  its owner. Without the revoke, a missing view, for example after a failed rebuild, makes
  `sensor_glucose` resolve to `public.sensor_glucose` alone: the app then sees **only the last 30
  days with no error** (measured: 8,640 rows instead of 110,304), and soft deletes of cold rows are
  silently lost. With the revoke, that case is a loud 42501.

## Mover (`04_mover.sql`, `04b_cycle.sql`, `results/04*`)

`tiering.move(tbl, cutoff)`, as `cloud_tiering`, runs one transaction per tenant: it sets the tenant
GUC (FORCE RLS applies to it too), then `WITH m AS (DELETE FROM hot … WHERE timestamp < cutoff
RETURNING …) INSERT INTO cold SELECT … FROM m`. Every snapshot therefore sees each row on exactly one
side. Then `tiering.compress` compresses new or partial chunks and REINDEXes them, and hot is
VACUUMed. PG17's `MAINTAIN` privilege lets `cloud_tiering` VACUUM and REINDEX hot without owning it.

| Step | Time | Hot (heap + idx) | Cold | Check |
|---|---|---|---|---|
| before: today's table | | 1,343 MB (546 + 798), 2,182,464 rows | — | 36 tenants, md5 per tenant recorded |
| first move (cutoff 30 days) | 42 s, 1,871,440 rows | unchanged, 1,343 MB | | **counts and per-tenant md5 equal** |
| compress 12 chunks | 12 s | | 115 MB | |
| VACUUM hot | 0.4 s | 1,344 MB (space reusable, not returned) | | |
| REINDEX TABLE CONCURRENTLY hot (online) | 26 s | 657 MB (546 + 111) | | |
| VACUUM FULL hot (blocks hot for its duration) | 7.4 s | **189 MB (78 + 111)**, 311,024 rows | | |

Total after the first move is 304 MB against 1,343 MB for today's table. On prod, the heap only
shrinks with a rewrite. VACUUM FULL blocks glucose reads and writes for its duration, about minutes
on prod's hot remainder; pg_repack would avoid that. Until then the freed heap is reused by new rows
but never returned to the disk.

Then 20 simulated days. Each day: insert 10.4k readings, flip `is_duplicate` on 2% of the last 3
days, move the day that crossed 30 days, compress, VACUUM.

- Each cycle: move 0.47–2.6 s, compress + REINDEX 0.2 s, VACUUM 0.1–1 s.
- **Hot heap: flat at 81 MB** for all 20 cycles.
- **Hot indexes: 111 → 174 MB, converging, not leaking.** Each tenant's insert point sits in the
  middle of the B-trees, so pages split 50/50, and leaf density settles at 57–59%
  (`04f_hot_index_density.txt`) after the 90% that a REINDEX leaves. Today's table has the same
  steady state. A periodic REINDEX CONCURRENTLY is optional.
- **Cold: 62–65 bytes a row** after autovacuum. Two fixes were needed:
  - The chunk that receives each day's rows kept the B-tree entries of rows it had since compressed:
    34 MB after 10 days, empty heap. VACUUM does not return them. A REINDEX of the chunk does (21 ms),
    so `tiering.compress` now runs one after each compression.
  - The per-cycle snapshots also showed dead space (+3 MB a day) that autovacuum returned later
    (153 → 129 MB).
- **After 20 cycles: counts and md5 equal for all 36 tenants** (2,286,144 rows).

## Q1. Writes through the combined view (`ef-probe/probe.cs`, `results/05_ef_*.txt`)

EF Core 10 / Npgsql 10.0.3 (nocturne's versions), with nocturne's tenant query filter and the GUC set
when the connection opens. Each write ran in a transaction that was rolled back. The tenant has 363
days and 110,304 rows, of which 101,664 are cold.

| Step | Union view (INSTEAD OF trigger) | Today's table | Split: `ToTable("public")` + `ToView` |
|---|---|---|---|
| `AddRange` 500 + `SaveChanges` (`INSERT … RETURNING sys_created_at`) | 500 saved, defaults returned, 262 ms | 500, 249 ms | 500, 245 ms |
| tracked update, hot row | 1, 71 ms | 1, 43 ms | 1 |
| tracked update, cold row | **1**, 77 ms | 1, 12 ms | **DbUpdateConcurrencyException** |
| tracked update moving a cold row's timestamp | **1**, visible at the new time, 72 ms | 1, 10 ms | DbUpdateConcurrencyException |
| tracked delete, cold row | 1, 66 ms | 1, 12 ms | DbUpdateConcurrencyException |
| stale update (row does not exist) | DbUpdateConcurrencyException (correct) | same | same |
| `ExecuteUpdate` soft delete, one cold day | **288**, 143 ms | 288, 49 ms | **0** (silent) |
| `ExecuteUpdate`, 2 days across the hot/cold boundary | **576**, 118 ms | 576, 67 ms | **291** (silent) |
| `ExecuteUpdate`, 200 cold rows by id list | 200, 206 ms | 200, 105 ms | **0** |
| `ExecuteDelete`, 200 cold rows by id list | 200, 105 ms | 200, 16 ms | **0** |
| `ExecuteUpdate` soft delete of the whole source | **110,304, 37.4 s** | 110,304, 4.9 s | **8,640** (silent) |
| insert for another tenant | 42501 (RLS, same message) | 42501 | 42501 |

**Answer: write through the view.** INSTEAD OF triggers report the row count EF expects: a trigger
that returns the row counts as one row. EF therefore never throws a false
`DbUpdateConcurrencyException`, still throws a real one, and gets `RETURNING` values. Writing to hot
directly and reading the union (EF's `ToTable` + `ToView`, the "simpler" option) is wrong. nocturne
edits cold rows all the time (soft delete, restore, stream flags, duplicate flags, attribution), and
every such write then either throws or, for `ExecuteUpdate`/`ExecuteDelete`, **silently does
nothing**. Making that work would need a "rehydrate before write" call at every write site upstream.
The trigger route needs **no upstream change for writes**.

The cost is per-row trigger overhead: single-row writes take 66–77 ms against 10–43 ms (the probe's
loading query included), and bulk statements are about 8x slower (37–41 s for a 110k-row source
delete). The same change written set-based on cold takes 4.6 s (`07b_fallback.txt`), so the time is
the trigger's, not Timescale's. A source delete is rare and starts from the UI. If it has to be fast, a
nocturne seam that hands whole-source deletes and restores to a set-based implementation would remove
the cost; this spike does not propose one.

## Q2. Dedup across hot and cold (`06_dedup.sql`, `results/06_dedup.txt`)

nocturne already dedups on the app side: `SplitUpsertsAsync` → `GoverningRowsBySyncKeyAsync`
(`data_source = ANY … AND sync_identifier = ANY …`), and the legacy-id lookups in
`SplitLegacyIdUpdatesAsync`/`InsertUnblockedAsync`, all through EF with unqualified names. Through the
union these lookups **see cold rows with no change**. A re-send of 50k cold readings found 49,758
(sync keys) and 49,767 (legacy ids) matches; the rest are rows soft-deleted in the seed, which the
lookup is meant to skip.

| Lookup (prepared, arrays as parameters) | Union view | Today's table | Union + time bound (batch range ± 1 day) |
|---|---|---|---|
| sync keys, 500 | 40–49 ms | 5–6 ms | **2.2–2.8 ms** |
| sync keys, 50,000 | 1.2–1.6 s | 0.13–0.15 s | 0.47–0.49 s |
| legacy ids, 500 | 34–44 ms | 2.5–6 ms | (not run) |
| legacy ids, 50,000 | 0.89 s | 0.09 s | (not run) |

The backstop for a writer that skips the find step, or races it, is
`tiering.sensor_glucose_cold_dedup`. It is called from the INSERT trigger when `tiering.cold_dedup` is
on, does a time-bounded (± 1 day) check against cold, and raises **the same SQLSTATE 23505 and
constraint name** (`ix_sensor_glucose_tenant_source_sync_id` / `…_legacy_id`) as hot's unique index,
so nocturne's existing handling applies. Without it, an insert that bypasses the find step created a
second live row with a key that was in cold.

| Insert of new readings | Time |
|---|---|
| 50k, one statement, today's table | 1.84 s |
| 50k through the view, no backstop | 3.13 s |
| 50k through the view, with backstop | 11.6 s |
| 500 single-row INSERTs (how EF sends a `SaveChanges` batch), without / with backstop | 154 / 270 ms |

The cloud's set-based integrity check (live keys present in both tiers, all tenants) takes 0.29 s for
sync keys and 0.22 s for legacy ids, and found 0. **Recommendation:** rely on nocturne's find step
(which works unchanged), run the integrity check after each mover run, and turn the backstop on only
if a writer that skips the find step appears. Bounding the lookups by time (optional upstream item 3)
makes them faster than today's.

## Q3. Edits and soft deletes of cold rows (`07_cold_edits.sql`, `07b_fallback.sql`, `results/07*.txt`)

As `nocturne_app` through the view, committed, with the session's decompression guard set to 1,000
(the trigger lifts it for itself). **No unique-index error**: cold has no index that depends on
`deleted_at`.

| Write | Time |
|---|---|
| soft delete one cold row by id, tenant as a value (first touch decompresses one batch) | 41 ms |
| undo it / correct its `mgdl` (batch already decompressed) | 7 / 6 ms |
| the same row by `(id, timestamp)` | 2.3 ms |
| soft delete one cold day (288 rows) / undo | 129 / 91 ms |
| soft delete the tenant's whole source (110,304 rows) | 41.3 s |
| recompress the 13 chunks it made partial + VACUUM | 1.0 s + 0.23 s (cold 224 → 154 MB) |
| restore the source (nocturne's undo) / recompress | 40.8 s / 0.92 s (155 MB) |
| *fallback, set-based as `cloud_tiering`:* move one cold day back to hot | 18 ms (287 rows) |
| *fallback:* move the whole source back to hot | 3.95 s (101,664 rows) |
| *set-based soft delete of the source in cold* | 4.6 s |

**Edits work in place on compressed chunks**, and the trigger moves a row back to hot only when its
timestamp changes. Moving rows back is not needed as a general fallback. It is fast set-based, but it
would only help if nocturne called it, so it is the same seam as in Q1. After every run the per-tenant
checksums still differed from ref in 25 rows of the edited tenant, all explained: 1 deliberate edit,
and 24 rows the seed dated `deleted_at` in the future, which the restore's `deleted_at > now() - 1
hour` also restored. The second is an artefact of the synthetic clock, not of tiering.

**Rolled-back writes leave bloat on cold**, as in the previous spike. After this section and the EF
probe's rollbacks, cold was 188 MB. VACUUM returned nothing; REINDEX of the chunks (57 ms) brought it
to 134 MB. After the rolled-back `decompress_chunk` tests in Q5 it was 902 MB, and REINDEX (0.26 s)
again returned it to 134 MB. A nightly REINDEX of the cold chunks belongs in the cloud's
maintenance.

## Q4. Reads and isolation (`08_reads.sql`, `09_leaks.sql`, `results/08_reads.txt`, `results/09_leaks.txt`)

As `nocturne_app`, the same tenant, tenant and times as values (as EF sends them), median of 7 runs,
execution time + planning time. Hot holds the last 30 days.

| Query | Union view | Today's table |
|---|---|---|
| R1 last 48 h, newest first (hot) | 0.18 ms (+0.30) | 0.25 ms (+0.16) |
| R2 latest value, **unbounded** | **172 ms** (+3.7) | 0.03 ms (+0.22) |
| R2b latest value, 1-day bound | 0.03 ms (+0.34) | 0.02 ms (+0.15) |
| R3 last 30 days, 3 columns (hot) | 3.8 ms (+0.6) | 2.9 ms (+0.2) |
| R4 last 90 days, 3 columns (60 cold + 30 hot) | 18.3 ms (+0.8) | 11.5 ms (+0.3) |
| R5 last 90 days, daily mean | 25.1 ms (+1.0) | 16.6 ms (+0.3) |
| R6 30 days, 90–120 days ago, all columns (cold) | 8.5 ms (+0.8) | 10.6 ms (+0.3) |
| R7 full-history export, 110k rows | 381 ms (+3.0) | 171 ms (+0.3) |
| R8 whole-history count | 75 ms (+1.7) | 23 ms (+0.2) |
| R9 one old row by id (cold) | 0.61 ms (+1.4) | 0.01 ms (+0.07) |
| R10 v3 history page from 200 days back (`sys_updated_at`) | **41 ms** (+2.6) | 0.09 ms (+0.13) |
| R1 / R5 as generic plans (Npgsql auto-prepare) | 0.36 / 26.5 ms | 0.28 / 26.3 ms |

- **Hot-window reads, which are most traffic, cost the same as today.** A time bound excludes every
  cold chunk; the plans show the cold branch pruned at plan time, or at run time for generic plans.
- **Ranges that reach cold** take about 1.5x, and planning goes from 0.2–0.3 ms to 0.6–3.7 ms.
- **The unbounded latest value is the previous spike's barrier problem again.** Merge Append asks the
  cold branch for its newest row, and inside the security-barrier view Timescale cannot use ordered
  chunk append. It decompresses the tenant's whole cold history (100,143 rows) and top-N sorts it.
  The barrier cannot be dropped (previous spike, `15_barrier_leak.sql`). The fix is upstream item 1.
- **Deep `sys_updated_at` paging** (v3 history) decompresses the tenant's cold chunks on every page:
  41 ms a page instead of 0.09 ms.

**Isolation holds through the union** (subset of the previous spike's leak tests). With tenant 1 set:

- 110,304 own rows visible, 0 rows of another tenant, 1 distinct tenant.
- Another tenant's cold row by id: 0. Updating or deleting it: 0 rows.
- INSERT for another tenant: 42501, the same RLS message as today.
- Moving an own row to another tenant: 42501 for hot (RLS) and for cold (the trigger's check), also
  when the move changes the timestamp.
- Reading `cold.*` or a chunk, calling the `tiering.*` functions or the mover, replacing the view: all
  42501.
- A non-leakproof function in WHERE was called 110,304 times (and 90,149 on the cold range with
  index scans off) and saw **0** other-tenant rows.
- Empty tenant GUC: 0 rows, insert refused.
- Share without `glucose.read`: 0. Share with the 24-hour clamp, full-history share, clamped member:
  the same counts as the RLS table.

## Q5. Collisions with nocturne (`10_collisions.sql`, `10b`–`10d`, `12_event_trigger.sql`)

The previous spike's list, re-checked:

| What nocturne does | Previous design (whole table converted) | Hot/cold |
|---|---|---|
| `ReconcileShareRlsPoliciesAsync` (ENABLE/FORCE RLS, recreate policy, every startup) | startup throws | **works**: hot is a plain table; cold is not in the EF model |
| `VerifyRlsAsync` | would throw | **works**: hot keeps its RLS; it checks only named tables in `public` |
| `ConcurrentIndexBuilder` (`CREATE/DROP INDEX CONCURRENTLY`) | refused on a hypertable | **works** on hot; cold keeps its own index set |
| Unique indexes without `timestamp`, dedup by 23505 | cannot exist | **kept** on hot; cold dedup by nocturne's find step (Q2) |
| Sync upsert moving `timestamp` across chunks | refused | hot: plain UPDATE; cold: the trigger moves the row back to hot |
| `AddColumn` (nullable, constant default, `CURRENT_TIMESTAMP` default) | non-constant default refused | **works**: event trigger adds it to cold (a `CURRENT_TIMESTAMP` default is added as the constant hot's rows got, then set as the default) and rebuilds the view |
| `DropColumn` | blocked by the view | without a hook: blocked by the view (startup fails). With the event trigger: **works**, mirrored on cold |
| `RenameColumn` | works | **works**, mirrored by attnum. Matching by name read it as drop + add and **dropped cold's values** on the first run; fixed, all 520,996 values kept |
| `AlterColumn` type (even `varchar(32)` → `varchar(64)`) | refused | hot works; **cold refuses while it holds compressed chunks**, so the migration fails loudly. The fix is to decompress every chunk, alter, recompress: 33 + 20 + 8 s for 2M rows here, with disk for the uncompressed table |
| Data migration (`UPDATE`/`DELETE` over the table) | refused on compressed chunks | **runs on hot only**: 8,641 rows updated, 101,664 cold rows never seen, **no error** |
| Tenant deletion | — | cascades into cold through the FK (86 ms) |
| Patient device deletion (FK `SET NULL`) | — | hit Timescale's 100k decompression guard in nocturne's session. Needs `ALTER ROLE nocturne_app SET timescaledb.max_tuples_decompressed_per_dml_transaction` (previous spike: above the largest tenant's history) |

**Keeping cold and the view in step without an upstream hook:** two event triggers, created once by
a superuser, with SECURITY DEFINER functions owned by `cloud_tiering`. At `ddl_command_start` on
`ALTER TABLE`/`DROP TABLE` they drop the union view. At `ddl_command_end` they run
`tiering.sync_columns` and `tiering.rebuild`. Both run inside nocturne's migration transaction, so a
migration and its cold counterpart commit or fail together. Each migration statement took 7–14 ms
including the rebuild, and the reconciler's every-startup ALTERs trigger a rebuild too. `sync_columns` matches columns
by the hot table's attnum (recorded after each sync), mirrors renames and drops, adds new columns, and
**raises rather than drops** a cold column it cannot account for. Without event triggers, the
alternative is an `IDatabaseLifecycleHook` (before/after migrations) upstream. nocturne has no hook
point today: `RunMigrationsAsync` applies migrations at startup.

Two rules remain that upstream has to know about (summary item 2):

1. A data migration on a tiered table needs a cloud counterpart for cold.
2. A type change on a tiered table needs a planned decompression. A cheaper fix, untested here:
   create cold with the widest compatible types (`text` for `varchar(n)`, `bigint` for `integer`) and
   cast to hot's types in the view, so widenings need only a view rebuild.

## Q6. Is it worth it (`11_aps.sql`, `results/11_aps.txt`, `13*`, `14_projection.py`)

| Table (synthetic) | Today's layout | Cold | Ratio |
|---|---|---|---|
| `sensor_glucose` (2.39M rows, 14 indexes) | 1,607 MB, 705 B/row | 134 MB for 2.08M rows, 62–68 B/row | **~10x** |
| `aps_snapshots` (403k rows; 15 model indexes; jsonb as the model types it: `suggested_json`, `enacted_json`, the five `predicted_*_json`, `loop_json`, `override_json`) | 967 MB (780 heap, 22 toast, 165 indexes), 2,514 B/row | 212 MB, 552 B/row | **4.6x** (3.8x on data alone) |

Hot, the last 30 days, keeps today's layout: 189 MB packed, 254 MB once its indexes converge, 331 MB
after this spike's test churn (free space it reuses).

Projection inputs: prod is 80 GB (aps 26, glucose 17, temp_basals 8, pump_snapshots 7.5,
uploader_snapshots 7.5) and grows 0.4–0.5 GB a day. Growth is split by current size, which is an
assumption. temp_basals is assumed to compress 8x and pump/uploader snapshots 4.6x. Import jumps are
excluded; imported history lands in cold after one mover run, so tiering would save more there.

| Growth | Tiered | Now | 12 months | 24 months | Saved at 12 / 24 months | EUR/month saved at 12 / 24 | EUR saved over 24 months |
|---|---|---|---|---|---|---|---|
| 0.4 GB/day | none | 80 GB | 226 GB | 372 GB | | | |
| 0.4 | glucose + aps (measured) | 50 GB | 131 GB | 212 GB | 95 / 160 GB | 5.4 / 9.1 | 135 |
| 0.4 | all five (3 ratios assumed) | 34 GB | 81 GB | 127 GB | 145 / 245 GB | 8.3 / 14.0 | 205 |
| 0.5 GB/day | none | 80 GB | 262 GB | 445 GB | | | |
| 0.5 | glucose + aps (measured) | 51 GB | 152 GB | 253 GB | 110 / 192 GB | 6.3 / 10.9 | 156 |
| 0.5 | all five (3 ratios assumed) | 36 GB | 94 GB | 153 GB | 168 / 292 GB | 9.6 / 16.7 | 237 |

At a Volume's price, the money does not justify the work and the risks above: under 17 EUR a month
by month 24. What tiering does buy is a growth slope cut to roughly a half (glucose + aps) or a third
(all five), backups about that much smaller (compressed chunks dump compressed, previous spike), and
time on a fixed disk: about 300 or 600 days instead of about 100 before 45 GB free runs out. Do it
when one of those, not the euros, is the reason.

## Cutover outline (from the measurements; the previous spike's image and restore steps first)

1. Create `cloud_tiering`, the schemas, `cold.*`, the event triggers, `tiering.*`, and the view
   (unused until the search path changes).
2. Run the first move online, one transaction per tenant. Here it took 42 s for 1.87M rows; prod's
   ~25M rows older than 30 days would take roughly 10 minutes. Then compress, and verify per-tenant
   counts and md5 against values recorded before.
3. Switch `nocturne_app`'s `search_path` to `tenant_views, public`, revoke its grants on the hot
   table, set its decompression guard, and restart the API.
4. Return the space: REINDEX CONCURRENTLY of hot (online), then VACUUM FULL of hot in a short window
   (or pg_repack).
5. Schedule the daily mover (move, compress + REINDEX touched chunks, VACUUM hot, integrity check)
   and the nightly REINDEX of cold chunks.

## Not tested

- The mover running against concurrent writes under load. The trigger's hot-then-cold fallback and
  the mover's row locks should handle a row moved mid-write; that reasoning is untested.
- nocturne's real repositories. The EF probe uses a minimal entity with the same mapping style.
- The wide-types idea for type changes.
- `REINDEX CONCURRENTLY` on a cold chunk.
- `temp_basals`, `pump_snapshots` and `uploader_snapshots` ratios.
- Real data. The previous spike measured 11–13x for real `sensor_glucose` rows, so the 10x here is
  probably conservative.

## Files

`01_schema.sql` roles, hot, ref (today's layout, every row ever written), cold ·
`02_seed.sql` 2.18M readings · `03_tiering.sql` view, trigger, mover, compress, backstop ·
`04_mover.sql` first move and space · `04b_cycle.sql`/`04b_cycles.sh` daily cycles ·
`04c_cold_growth.sql` cold growth diagnosis · `ef-probe/probe.cs` Q1 (run outside the repo) ·
`06_dedup.sql` Q2 · `07_cold_edits.sql`, `07b_fallback.sql` Q3 · `08_reads.sql`, `09_leaks.sql` Q4 ·
`10_collisions.sql` (its name-based sync is superseded by `10_sync_columns.sql`) and
`12_event_trigger.sql` Q5 · `11_aps.sql`, `14_projection.py` Q6. `results/` holds the raw output of
each.
