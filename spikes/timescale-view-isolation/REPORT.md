# Spike: TimescaleDB columnstore with view-based tenant isolation

Spike, not for merge. Local Docker only (`timescale/timescaledb:latest-pg17`: PostgreSQL 17.12,
TimescaleDB 2.32.1), synthetic data shaped like `sensor_glucose`. No production data was read or
copied. Scripts and raw output are next to this file (`*.sql`, `results/`).

> Work in progress: sections are filled in as each measurement completes.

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
