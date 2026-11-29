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
