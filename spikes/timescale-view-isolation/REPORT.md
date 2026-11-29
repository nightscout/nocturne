# Spike: TimescaleDB columnstore with view-based tenant isolation

Spike, not for merge. Local Docker only (`timescale/timescaledb:latest-pg17`: PostgreSQL 17.12,
TimescaleDB 2.32.1), synthetic data shaped like `sensor_glucose`. No production data was read or
copied. Scripts and raw output are next to this file (`*.sql`, `results/`).

## Summary

**Verdict: go with conditions. It works, but the case on `sensor_glucose` alone is thin.** A
security-barrier view over a columnstore hypertable isolates tenants as well as today's RLS (every
leak test matched, including non-leakproof functions against Timescale's own scan nodes). The
conversion can be done online, with no data loss and a few minutes of API downtime. What it buys
is about 13 GB of disk. A Hetzner Volume buys that for well under a euro a month, so do it only if
growth (or `aps_snapshots`, 26 GB, unmeasured here) makes disk the real constraint.

- **Expected saving on prod:** `sensor_glucose` 17 GB → about 3–4 GB (with a 30-day uncompressed
  window), so about 13 GB of the 45 GB free comes back once the old copy is dropped. Synthetic data
  measured 4.4x on the whole table and 6.5x after a batched conversion. Real rows compress better
  (11–13x on the data in the earlier spike), but the recent uncompressed window and the indexes on
  it dominate what is left.
- **Conditions (all before the conversion):**
  1. Use a custom image `FROM postgres:17.6` plus Timescale's Debian package, never
     `timescale/timescaledb`. That image uses musl, and every text index on the existing data
     directory reads as corrupt under it.
  2. Fix the restore drill. On the stock image it passes today with **0 glucose rows**. It needs the
     same image, `timescaledb_pre_restore()`/`post_restore()` in the restore stream, and a row-count
     check.
  3. Land the upstream seam (below).
  4. Bound the latest-value queries by time.
  5. Set up maintenance: recompression policy and periodic REINDEX of the compressed chunks.
  6. Add the TSL notice to the third-party notices.
- **Upstream nocturne changes** (each is a no-op or correct on plain PostgreSQL):
  1. A configured list of view-isolated tables, which `ReconcileShareRlsPoliciesAsync` skips and
     `VerifyRlsAsync` checks as "no app grant, barrier view present".
  2. `IDatabaseLifecycleHook` (before and after migrations), with no implementation upstream.
  3. `ConcurrentIndexBuilder` builds on a hypertable with `transaction_per_chunk` instead of
     `CONCURRENTLY`.
  4. A sync upsert that moves `timestamp` does delete + insert instead of an update.
  5. A per-tenant advisory lock around find-then-insert upserts, so dedup no longer depends on the
     partial unique indexes.
  6. Every latest-value read carries a time bound (`timestamp > now() - interval '…'`). The stream
     reads in `SensorGlucoseRepository` already take a `since`; the others need checking.
  7. `GlucoseStreamFlags` and other by-id writes pass the tenant and the time window as values.
  8. A guard test naming the converted tables. It fails a migration that uses `CONCURRENTLY`, a
     type change, a non-constant default or a whole-table `timestamp` rewrite on one of them.
- **Biggest risks:**
  - **Backups that look fine and are not.** The stock-image drill passes with no glucose data.
    A plain restore silently drops the hypertable's FKs and doubles its chunk indexes. Replaying a
    dump into a non-empty database silently doubles every compressed batch, because compressed
    chunk tables have no unique index. This happened once in this spike and was repaired.
  - **Reads get slower.** Most reads take 2–4x longer, and planning takes 3–7 ms per statement.
    An unbounded latest-value read goes from 0.05 ms to 96 ms because the barrier defeats ordered
    chunk append.
  - **Upstream migration friction.** Any nocturne migration touching a converted table can break
    cloud startup. The guard test and a cloud CI job against a converted database are the only
    defence.
  - **Bloat from failed writes.** A failed or rolled-back write on compressed chunks leaves the
    decompressed rows' index pages behind. VACUUM does not return them; REINDEX does (7.4 GB here).
  - **Dedup moves into the app.** At-most-one per sync key moves from a database unique index to an
    application lock.

## Main design question: how much of this has to live in nocturne?

The owner allows Timescale to be nocturne-cloud only. Three shapes were compared:

- **(a) zero or near-zero nocturne changes.** nocturne-cloud runs its own SQL after nocturne's EF
  migrations: converts `public.sensor_glucose` to a hypertable, turns RLS off on it, revokes
  `nocturne_app`, and creates `tenant_views.sensor_glucose`, a security-barrier view with the same
  name. `nocturne_app`'s `search_path` is `tenant_views, public`, so the unqualified SQL that EF and
  the repositories emit resolves to the view.
- **(b) a small seam in nocturne** that nocturne-cloud fills.
- **(c) a fuller ports-and-adapters split** of time-series storage.

### Collisions between nocturne and a converted table (`05_collisions.sql`, `results/05_collisions.txt`)

| What nocturne does | Where | Result on a columnstore hypertable |
|---|---|---|
| `ALTER TABLE … ENABLE/FORCE ROW LEVEL SECURITY`, `DROP/CREATE POLICY share_category_read` on every tenant table, every startup | `DatabaseInitializationExtensions.ReconcileShareRlsPoliciesAsync` (Program.cs) | **ERROR: operation not supported on hypertables that have columnstore enabled.** Startup throws. |
| Requires `relrowsecurity`, `relforcerowsecurity` and the share policy on every tenant table, every startup | `VerifyRlsAsync` | Would throw: the table must not have RLS (columnstore refuses it). |
| `ALTER TABLE … SET (autovacuum_*_scale_factor)` | `ReconcileTenantTableStorageParametersAsync` | Works. |
| `CREATE INDEX CONCURRENTLY` / `DROP INDEX CONCURRENTLY` | `ConcurrentIndexBuilder`, required by `ConcurrentIndexBuildGuardTests` for every index on an existing large table | **ERROR: hypertables do not support concurrent index creation**; the drop fails too. Any future index migration on the table breaks startup. Timescale's alternative is `WITH (timescaledb.transaction_per_chunk)`. |
| Unique indexes without the time column: `PK (id)`, `(tenant_id, legacy_id)`, `(tenant_id, data_source, sync_identifier)` | model | **ERROR: cannot create a unique index without the column "timestamp"**. The PK must become `(id, timestamp)` and the two dedup keys cannot be enforced by the database at all without changing their meaning. |
| `AddColumn` nullable, or `NOT NULL DEFAULT false` | migrations | Works on compressed chunks. The view does not show the new column until it is recreated. |
| `AddColumn … NOT NULL DEFAULT CURRENT_TIMESTAMP` (`HasDefaultValueSql`) | migrations | **ERROR: cannot add column with non-constant default expression to a hypertable that has columnstore enabled.** |
| `AlterColumn` type | migrations | **ERROR: operation not supported on hypertables with compressed chunks** (and, without compression, blocked by the view). |
| `DropColumn` | migrations | Blocked by the dependent view; works once the view is dropped. |
| `RenameColumn`, `RenameTable` | migrations | Work; the view follows by OID (and keeps the old column name in its own output). |
| Whole-table data migration updating `timestamp` (`TruncateRecordTimesToTheMillisecond`) | migrations | **ERROR: cannot update column "timestamp" of a compressed chunk** when a unique index contains `timestamp`. |
| Moving a reading's `timestamp` across a chunk boundary (sync re-import re-corrects a time zone) | `SyncUpsertRepositoryBase` | **ERROR: new row … violates check constraint** even with both chunks uncompressed: Timescale does not move rows between chunks on UPDATE. Within one chunk it works. |

**So (a) with zero nocturne changes is not possible**: the first startup after the conversion throws in
`ReconcileShareRlsPoliciesAsync`, before the app serves anything.

## Licence (question 7)

Columnstore is Timescale License (TSL) code, not Apache-2. Text checked:
`tsl/LICENSE-TIMESCALE` on timescale/timescaledb `main`, "Posted Date: September 24, 2020".

- §2.1(b) grants use "solely as incorporated into or utilized with Your Value Added Products or
  Services". §3.10 defines those as products that use Timescale "as a back-end function or part of a
  software stack … in support of larger value-added products or services" that (i) are "not
  primarily database storage or operations products or services", (ii) add "substantial value of a
  different nature", and (iii) whose users "are prohibited, either contractually or technically,
  from defining, redefining, or modifying the database schema … such as through use of the Timescale
  Data Definition Interfaces".
- Nocturne Cloud fits: users get a diabetes app over HTTP and never reach SQL, DDL or the database.
  What the TSL forbids is offering Timescale itself (a DBaaS, or a wrapper that exposes its DDL/DML).
- Two conditions to keep: §2.1(b)(1) asks that customers be **notified** that the Timescale software
  is under the TSL, with a copy or URL of it (a line in the terms or the third-party notices page
  does it), and §3.10(iii)/(b)(2) means no feature may ever let a user run DDL against the database
  (custom reports or MCP tools that emit SQL would have to stay DML-only over app-defined objects).
- Self-hosters are not affected if Timescale stays in nocturne-cloud. If upstream nocturne shipped
  with Timescale, a self-hoster's own instance is "Internal Use" (§2.1(a)), also allowed, but the
  Apache-2 builds some distributions ship (e.g. Debian's) do not include columnstore at all.

Not legal advice; a lawyer should confirm the notification wording.

### What nocturne code would hit at runtime (read from the code)

- **Sync upsert moves timestamps in place.** `SyncUpsertRepositoryBase.UpsertAsync` finds the row by
  `(data_source, sync_identifier)` and saves the tracked entity with the new `Timestamp`
  (`UPDATE … SET "timestamp" = … WHERE id = …`). On a hypertable that fails when the new time is in
  another chunk, and fails for any row in a compressed chunk while a unique index contains
  `timestamp` (measured above). It has to become delete-then-insert of the same id when the time
  changes. That is safe on plain PostgreSQL too, so it can go upstream.
- **The unique keys are the race backstop.** The upsert is find-then-insert with no lock; two
  concurrent uploads of the same reading are stopped by `ix_sensor_glucose_tenant_source_sync_id` /
  `ix_sensor_glucose_tenant_legacy_id` (23505). A hypertable can only hold those with `timestamp`
  added, which no longer stops the same key arriving with two different times. Keeping the guarantee
  needs a per-tenant advisory lock around the upsert (the tenant stream lock in `GlucoseStreamFlags`
  is the existing pattern) or a small non-hypertable key table.
- **Lookups by `id` alone** (`WHERE id = @id`, `id = ANY(@ids)`: EF's key, soft delete, restore,
  `GlucoseStreamFlags.WriteAsync`) cannot prune chunks. Measured in the performance section.
- Raw SQL in the repositories names tables unqualified (`FROM sensor_glucose`), no connection string
  sets `Search Path`, and no code qualifies `public.`, so a `search_path` of `tenant_views, public`
  does redirect every read and write. Nothing reads `xmin` on these tables.
- `TenantConnectionInterceptor` writes the same five GUCs the view reads, on every open, so the view
  needs no interceptor change. `HistoryClampLiftExtensions` lifts the clamp by GUC, which the view's
  check option honours the same way. One difference: a refused write is SQLSTATE 44000
  (`with_check_option_violation`) through the view, not 42501.

### Verdict per shape

| | (a) cloud-only SQL, zero nocturne change | (b) small seam in nocturne | (c) ports and adapters |
|---|---|---|---|
| Works? | **No.** Startup throws in `ReconcileShareRlsPoliciesAsync` (ENABLE RLS is refused on a columnstore hypertable) and `VerifyRlsAsync` would refuse the table. Sync re-imports that move a time fail. Migrations with `CONCURRENTLY`, `ALTER TYPE`, `DROP COLUMN` (view dependency) or a `now()` default fail at startup. | Yes, with the changes below. | Yes. |
| Upstream change | none (does not run) | ~5 small, plain-Postgres-safe changes (below) | a storage port for each converted table, with the base repositories' behaviour (dedup, audit, soft delete, write-back, stream flags) re-implemented behind it |
| Cloud change | deploy SQL | deploy SQL + implementations of two hooks + a CI job | a second implementation of the sensor_glucose repository stack |
| Ongoing cost | n/a | every nocturne migration touching a converted table must be checked; a guard test and a cloud CI job running nocturne's migrations against a converted database catch it before deploy | every upstream change to the repository stack has to be mirrored; drift is silent |

The seam for (b), smallest set that is safe:

1. **Externally isolated tables.** A configured list (`Database:ViewIsolatedTables`, empty by
   default) that `ReconcileShareRlsPoliciesAsync` skips and `VerifyRlsAsync` checks differently:
   no RLS required, but `nocturne_app` must hold no privilege on the table, and a same-named view in
   the first `search_path` schema must exist with `security_barrier` and `check_option=cascaded`.
   Upstream behaviour with an empty list is unchanged.
2. **Migration hooks.** `IDatabaseLifecycleHook` (`BeforeMigrationsAsync`, `AfterMigrationsAsync`),
   no implementation upstream. The cloud drops the views before EF migrations and recreates them
   (from the table's current columns, `04_views.sql`'s `tenant_views.rebuild`) after, so `DROP
   COLUMN` and `ALTER TYPE` are not blocked and added columns appear.
3. **`ConcurrentIndexBuilder` aware of hypertables**: if the table is a hypertable, build with
   `WITH (timescaledb.transaction_per_chunk)` instead of `CONCURRENTLY` (and drop without it). One
   catalog lookup; plain PostgreSQL takes the existing path.
4. **Timestamp moves as delete + insert** in `SyncUpsertRepositoryBase` (and any other path that
   rewrites `timestamp`).
5. **Upsert race guard independent of the unique index**: a per-tenant advisory lock around the
   find-then-insert, so the unique keys can carry `timestamp` in the cloud without losing the
   at-most-one guarantee. Upstream keeps its keys; the cloud re-keys after migrations under the
   same index names, so later EF migrations that name them still resolve.

Measuring added two more items: time-bounded latest-value reads, and the tenant and time window as
values on by-id writes (summary items 6 and 7).

Plus a guard test upstream naming the tables the cloud converts, which fails a new migration that
touches one with an operation the columnstore refuses (`CONCURRENTLY`, column type change,
non-constant default, whole-table `UPDATE` of `timestamp`), so the author decides with the cloud
before merge rather than at deploy.

## Switching the prod image on the same data directory (question 5, `10_image_swap.ps1`, `results/10_image_swap.txt`)

Prod runs `postgres:17.6` (Debian trixie, glibc 2.41; databases use the libc `en_US.utf8`
collation). A data directory initialised by that image, with a text index over mixed-case,
punctuated and accented keys, was copied and started under two images:

| Image | Starts | Collation | `amcheck` on the text index | Timescale |
|---|---|---|---|---|
| `timescale/timescaledb:latest-pg17` (Alpine, **musl**) | yes | warns "has no actual collation version, but a version was recorded"; sort order changes (`-x` first, upper case before lower case) | **ERROR: item order invariant violated for index "t_s"** (the index is corrupt) | 2.32.1 |
| `postgres:17.6` + Timescale's Debian package (`image/Dockerfile`) | yes | recorded 2.41 = actual 2.41, same order as the source | passes | 2.32.1; hypertable + columnstore work |

**Do not swap to the official `timescale/timescaledb` image on the existing data directory.** Every
text index (`legacy_id`, `data_source`, `sync_identifier`, `device`, slugs, tokens) would be silently
misordered, which breaks unique checks and lookups. Use an image built `FROM postgres:17.6` plus
`timescaledb-2-postgresql-17` from Timescale's apt repository (`image/Dockerfile`, 1 layer, builds in
about a minute) and add `shared_preload_libraries=timescaledb`. A restart is needed for the preload;
`CREATE EXTENSION timescaledb` then runs as superuser (the extension is not trusted, so the migrator
cannot create it). Pin both the PostgreSQL minor and the Timescale version: a restore needs the same
Timescale version as the dump (next section). `restore-test.sh` must use the same image.

## Upstream impact (question 6)

Timescale does not need to become a nocturne dependency. With shape (b):

- Upstream nocturne keeps plain PostgreSQL, RLS on every table, and its current schema. The five
  seam changes are no-ops without configuration (empty isolated-table list, no lifecycle hook, the
  concurrent-index path unchanged when the table is not a hypertable). Two of them (timestamp moves
  as delete + insert, an upsert lock that does not lean on the unique index) are correct on plain
  PostgreSQL anyway.
- Detection at startup is not enough on its own: what has to be optional is not "is Timescale
  installed" but "which tables did the operator convert", because conversion is a deliberate,
  one-way operational step (re-keying, RLS off, grants moved to views). A configured list is the
  honest switch; `timescaledb_information.hypertables` can be used to cross-check it at startup.
- Separate migrations for Timescale are not needed upstream: nocturne-cloud owns the conversion
  SQL and the view rebuild, and re-runs the rebuild after each deploy's migrations.
- What self-hosters would never see: the musl/glibc image question, TSL notification, columnstore
  policies, `timescaledb_pre_restore` in backups.
- What upstream has to accept as a standing rule: a migration that touches a cloud-converted table
  must avoid `CONCURRENTLY` on it (or go through the hypertable-aware builder), column type changes,
  non-constant defaults and whole-table rewrites of `timestamp`; a guard test names the converted
  tables so this is caught in review.

## Isolation (question 1, `06_leaks.sql`, `results/06_leaks.txt`)

As `nocturne_app` with `app.current_tenant_id` = tenant 1 (104,833 rows of 9,465,285), B = the
view `tenant_views.sensor_glucose` reached unqualified through `search_path`, A = today's RLS table.

| # | Attempt | B: view over columnstore hypertable | A: RLS table |
|---|---|---|---|
| 1 | count own rows | 104,833 | 104,833 |
| 2 | read rows `WHERE tenant_id = <other>` | 0 | 0 |
| 3 | distinct tenants visible | 1 | 1 |
| 4 | read another tenant's row by id (compressed chunk) | 0 | 0 |
| 5 | INSERT a row for another tenant | refused: 44000 check option | refused: 42501 RLS |
| 7-8 | UPDATE another tenant's rows (by tenant, by id in a compressed chunk) | 0 rows | 0 rows |
| 9 | UPDATE own row `SET tenant_id = <other>` | refused: 44000 | refused: 42501 |
| 10 | DELETE another tenant's rows | 0 rows | 0 rows |
| 12-13 | read / write `public.sensor_glucose` directly | 42501 permission denied | n/a |
| 14-15 | read an uncompressed chunk / a compressed chunk table in `_timescaledb_internal` | 42501 permission denied (chunks inherit the hypertable's grants) | n/a |
| 16 | `SELECT … FROM ONLY public.sensor_glucose` | 42501 | n/a |
| 17-18 | `decompress_chunk`, `drop_chunks` | 42501 must be owner | n/a |
| 19-22 | `show_chunks`, `timescaledb_information.chunks`, `hypertable_size`, `approximate_row_count` | visible: chunk names, total size, total row estimate (no tenant data; `pg_class.reltuples` already shows A's total) | n/a |
| 23-24 | `pg_stats` (MCVs of `tenant_id`, `legacy_id`) | 0 rows (no privilege) | 0 rows (RLS hides stats) |
| 25-26 | error oracle: `1 / (CASE WHEN tenant_id = <other> THEN 0 ELSE 1 END)` (all rows; compressed range only) | no error | no error |
| 27 | existence oracle: insert own row with another tenant's `(id, timestamp)` | 23505 duplicate key | 23505 duplicate key (same oracle, on `id` alone) |
| 28-30 | create objects in `tenant_views`, replace the view, call `tenant_views.rebuild` | 42501 | n/a |
| 31-36 | non-leakproof `pg_temp` function (cost 0.0001) in WHERE: all rows / compressed range / last 48 h / other tenant's ids / join qual / subquery + LIMIT; other-tenant rows it was shown | **0** in every case | **0** in every case |
| 37 | generic cached plan re-run after switching tenant | only the new tenant's rows | same |
| 38 | tenant GUC empty string | 0 rows | 0 rows |
| 39 | tenant GUC empty: INSERT | refused 44000 | refused 42501 |
| 40 | tenant GUC malformed | 22P02 error | 22P02 error |
| 41-43 | share without `glucose.read` / with it, 24 h clamp / with full history | 0 / 283 (last 24 h) / 104,833 | same |
| 44 | clamped member read | 283 | 283 |
| 45 | clamped member INSERT dated 3 days ago | refused 44000 | **allowed** |
| — | `COPY sensor_glucose TO STDOUT` / `COPY public.sensor_glucose …` / `COPY … FROM STDIN` | "cannot copy from view" / permission denied / "cannot copy to view"; `COPY (SELECT …)` goes through the view | n/a |
| — | EXPLAIN ANALYZE as the app | shows only the caller's rows (after the InitPlan fix below); chunk names visible | shows only the caller's rows |

Sequences: the table has none (UUIDv7 ids), so there is nothing to leak through `nextval`.

Equivalence, and the two differences:

- The view gives the same isolation as the policies, on the same GUCs, including with Timescale's
  own scan nodes (`ColumnarScan`, `ChunkAppend`, vectorised filters): PostgreSQL applies the
  security-barrier ordering before Timescale sees the quals, and no test found a path around it.
- Neither protects against SQL that runs `set_config('app.current_tenant_id', …)` itself: the GUC is
  settable by `nocturne_app` in both designs. The view is exactly as strong as RLS here, not stronger.
- #45: the view's check option applies the share/clamp test to writes; the RLS policy is
  `FOR SELECT` only and lets a clamped member insert an old reading. Nocturne already lifts the clamp
  for insert-only saves (`NocturneDbContext.SaveChangesAsync`), so app behaviour should match, but
  the error code a refused write raises is 44000 instead of 42501.
- **Fix needed for performance, not isolation:** written as `tenant_id = NULLIF(current_setting(…),
  '')::uuid` (the policies' form), the predicate is a stable function call, which Timescale does not
  push into a compressed chunk's segment index: the first run decompressed all 1,312 batches of
  every tenant in each old chunk ("Rows Removed by Filter: 1,254,372") and EXPLAIN exposed those
  per-chunk totals. Written as a scalar subquery, `tenant_id = (SELECT NULLIF(current_setting(…),
  '')::uuid)`, it becomes an InitPlan, which Timescale does push (`11_pushdown.sql`: a 30-day
  compressed range drops from 131 ms to 0.4 ms; constant 1.2 ms, parameter 0.5 ms). The view is still
  auto-updatable with the check option.
- Row 11, soft delete of a row in a compressed chunk: **ERROR 0A000 cannot update column
  "deleted_at" of a compressed chunk** (see the performance section; it is a functional blocker,
  not a leak: it fails the same for the caller's own rows).

## Compression (question 2, `03_convert.sql`, `results/03_sizes.txt`)

Synthetic data: 9,465,285 rows, 165 tenants, 30–365 days each. 30-day chunks, `segmentby = tenant_id`,
`orderby = timestamp DESC`, chunks older than 7 days compressed (12 of 13).

| | Size |
|---|---|
| A: today's table (heap 2,368 MB + 14 indexes 3,460 MB) | **5,828 MB** |
| B: hypertable before compression | 5,967 MB |
| B: compressed chunks, before → after | 5,176 MB → **538 MB (9.6x)**; heap alone 2,049 → 537 MB (3.8x) |
| B: the one uncompressed (current) chunk | 792 MB |
| B: total | **1,331 MB (4.4x smaller than A)** |

Compressing 12 chunks took 48 s. Most of the saving is the indexes: a compressed chunk keeps one
small index on `(tenant_id, min/max timestamp)` instead of 14 B-trees. The synthetic `id` (UUIDv7) and
`legacy_id` (random hex) columns are high-entropy, so the data itself only reaches 3.8x; the earlier
spike on real rows measured 11–13x for `sensor_glucose`. For prod's 17 GB table expect roughly 2–4
GB after conversion (the uncompressed recent chunk dominates what is left).

## Performance (question 3, `07_perf.sql`, `results/07_perf.txt`, `16`/`17_softdelete*.sql`)

As `nocturne_app`, tenant with 361 days (104,833 rows). Median of 7 runs after a warm-up; reads are
EXPLAIN ANALYZE execution time (+ planning), writes are wall time, rolled back.

| Query | B: view over columnstore | A: RLS table |
|---|---|---|
| R1 last 48 h, newest first | 1.05 ms (+0.76 plan) | 0.29 ms (+0.44) |
| R2 last 30 days (mostly uncompressed) | 12.9 ms (+1.5) | 2.5 ms (+0.3) |
| R3 30 days, 90–120 days ago (compressed), 3 columns | 7.5 ms (+2.8) | 2.7 ms (+0.3) |
| R3b same, all columns | 12.8 ms (+2.9) | 3.0 ms (+0.4) |
| R4 latest value (`ORDER BY timestamp DESC LIMIT 1`) | **92 ms** (+4.3) | 0.03 ms (+0.2) |
| R5 one old row by `id` | 3.6 ms (+3.9) | 0.03 ms |
| R6 200 old rows by `id = ANY` | 38.8 ms (+7.1) | 0.34 ms |
| R7 old row by `legacy_id` (dedup lookup) | 4.4 ms (+4.0) | 0.03 ms |
| R8 v3 history page, last 2 days | 2.3 ms (+3.6) | 0.16 ms |
| R9 v3 history page from 200 days back (`sys_updated_at`) | **43.7 ms** (+5.1) | 0.18 ms |
| R10 90-day daily mean | 21.6 ms (+1.8) | 13.1 ms (+0.3) |
| R11 whole-history count | 31.2 ms (+3.6) | 14.8 ms (+0.3) |
| R1 / R3b with a generic plan (Npgsql auto-prepare) | 0.88 / 10.5 ms | 0.14 / 2.3 ms |
| W1 insert 100 new readings | 5.5 ms | 5.8 ms |
| W2 insert 288 readings into a compressed day | **270 ms** | 14 ms |
| W3/W4/W7 soft delete in a compressed chunk | **ERROR 0A000** cannot update column "deleted_at" of a compressed chunk | 5.3–5.8 ms |
| W5 `is_secondary_stream` on 200 old rows by id | **ERROR 53400** tuple decompression limit exceeded | 7.1 ms |
| W6 update one *recent* row by `id` | **648 ms** | 0.49 ms |

What drives the gaps:

- **`security_barrier` defeats Timescale's ordered chunk append** (`12`–`14_*.sql`). The same
  latest-value query takes 0.4 ms on the base table and 1.0 ms through a view without the barrier,
  but 50–92 ms through any barrier view: it decompresses the tenant's whole history and sorts. The
  barrier cannot be dropped: without it, `nocturne_app` read **1,246,892 rows of all 165 tenants**
  through a leaky function after `SET enable_indexscan = off` (`15_barrier_leak.sql`); with it, 0.
- **Planning is 3–7 ms per statement** on B (13 chunks; it grows with chunk count) against
  0.2–0.4 ms on A. Generic plans remove it, so auto-prepare helps once a statement is hot.
- **DML ignores the view's InitPlan tenant filter** when it decompresses: a time-hinted 200-row soft
  delete through the view decompressed every tenant's batches in range and hit the 100,000-tuple
  limit; by `id` alone it ran 158 s before hitting it. With the tenant also given as a value (EF's
  tenant query filter already adds `tenant_id = @p` to nocturne's queries) the same soft delete takes
  382 ms, the flag update on 200 rows 5.1 s, and a by-`id` update of one row 0.6–0.9 s; by
  `(id, timestamp)` 2.5–3 ms (`results/17_softdelete_tenant.txt`).
- **Soft delete is blocked outright** while the partial unique indexes (`… WHERE deleted_at IS NULL`)
  exist: Timescale refuses to update a column a unique index on a compressed chunk depends on. With
  those two indexes dropped it works (above).

### Soft delete on compressed chunks: workarounds

| Option | Effect | Cost |
|---|---|---|
| Drop the two partial unique indexes on the hypertable | soft delete works, 382 ms / 200 rows | the dedup guarantee moves to an app-level per-tenant lock (seam item 5); every edit decompresses whole 1,000-row batches that the policy later recompresses |
| Compress later (`compress_after` 30–90 days instead of 7) | edits to recent data, which is almost all of them, never touch compressed chunks | proportionally less saved; a 90-day horizon keeps ~90 days × 165 tenants uncompressed (≈ 2 GB on prod's shape); old-history deletes still need the option above |
| Delete + insert instead of update | does not help: a soft delete is an update of `deleted_at` | — |
| A separate deletions table (ids), anti-joined in the view | edits never touch compressed rows | the view stops being auto-updatable (needs INSTEAD OF triggers), every read pays an anti-join, and nocturne's soft-delete code changes; a redesign, not a workaround |
| Key every write by `(id, timestamp)` | by-id writes drop from ~0.9 s to ~3 ms | EF key and every `id = ANY(@ids)` path in nocturne change; upstream would carry a composite key it does not need |

The workable combination is the first two together: drop the partial unique indexes (with the
advisory-lock seam), compress after ~30 days, and accept that edits to older history cost hundreds
of milliseconds to seconds.
