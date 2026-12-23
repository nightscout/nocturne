# Overlap-safe migrations

Some operators run more than one API instance, or want to update without a gap. They run the new
image's `migrate` command while the old version still serves, start the new version beside it,
move traffic, and then stop the old one. For that minute or so, an older version reads and writes
a database that a newer version has migrated.

Every migration says whether that is safe. The operator asks before an update with
`migration-plan`, which lists the pending migrations with their declarations. If any pending
migration is not declared safe, the operator stops the old version before migrating, as a
single-instance install always does. See the operator page, "Database updates as a separate step",
in the portal docs (`src/Web/packages/portal/src/content/docs/updates.svx`).

## The declaration

Put one of these on the class that `dotnet ef migrations add` generated:

```csharp
[OverlapSafe]
public partial class AddQualityToSensorGlucose : Migration
```

```csharp
[NotOverlapSafe("Drops alert_tracker_state.confirmation_count, which versions before #1234 read.")]
public partial class DropTrackerConfirmationCount : Migration
```

```csharp
[OverlapSafe("Only rows of the new job are deleted; no older version enrols that job.")]
public partial class RetireSomeJob : Migration
```

`MigrationOverlapDeclarationGuardTests` fails a migration that carries neither, or both. The
migrations that predate the rule carry none; `migration-plan` reads them as not safe.

## The rule

A migration is overlap-safe when **every older version that this build upgrades from** keeps
working on the migrated schema, and the rows it writes after the migration need nothing that the
migration did to the rows before it. "Older version" means the previous release and every build of
`main` since the oldest release this build upgrades from, not only the build just before yours. An
operator who skips a version runs an even older one beside the new one.

That makes the rule "expand, then contract":

Safe (`[OverlapSafe]`):

- A new table, with row level security turned on and forced and its policies, in the migration
  that creates it. An older version does not know the table.
- A new nullable column, or a new column with a constant or stable default (`defaultValue`, or
  `defaultValueSql` such as `false` or `now()`). An older version does not name it, and its inserts
  get the default. A volatile default (`gen_random_uuid()`, `clock_timestamp()`) is evaluated for
  every existing row, which rewrites the table under a lock that stops an older version's reads and
  writes until it is done.
- An index that is not unique, built with `ConcurrentIndexBuilder.Build` as the repository requires
  for an index on an existing table.
- A dropped index that is not unique (with a reason). An older version's `ON CONFLICT` can need a
  unique one, and the guard cannot tell the two apart on a `DropIndex`, so it asks.
- A wider `varchar` (`varchar(16)` to `varchar(64)`, or to `text`), with a reason. PostgreSQL makes
  that change in the catalog alone.

Not safe (`[NotOverlapSafe("…")]`):

- Dropping or renaming a table or a column, even one that the previous version no longer uses.
  An older version can still map it, and its every read of that entity fails. The same holds for
  a sequence, a function, a procedure, a trigger, a view, a type or a schema, and for moving a
  table to another schema. The guard refuses `[OverlapSafe]` on a drop or a rename whatever the
  reason. The update that applies it stops the old version first, for a few seconds.
- A new `NOT NULL` column without a default, a new check, foreign key or unique constraint, or any
  other change of a column's type. An older version's inserts can fail, and most type changes
  rewrite the table under a lock. The guard refuses `[OverlapSafe]` on a type change it cannot read
  as a wider `varchar`, whatever the reason.
- A new or changed RLS policy, or row level security turned on or off, on a table that the
  migration did not create. A stricter `USING` hides rows from an older version, and a stricter
  `WITH CHECK` refuses its writes.
- A dropped unique index, unique constraint or primary key. An older version's `ON CONFLICT` then
  fails with 42P10, so its inserts fail. The guard refuses `[OverlapSafe]` on `DropUniqueConstraint`
  and `DropPrimaryKey` whatever the reason. It cannot tell whether a `DropIndex` or a raw
  `DROP INDEX` or `DROP CONSTRAINT` removes a unique one, so it asks for a reason, which says that
  it is not unique.
- A trigger, or a replaced function, that rejects or changes an older version's writes.
- Moving rows to another table (`INSERT … SELECT`). An older version keeps writing the old one.
- Making a required column nullable when the new code writes nulls. An older version that reads
  the row as a non-nullable value fails.
- Rewriting rows in place (a backfill, a reformat, a reclassification). An older version keeps
  writing the old shape after the migration has passed, and nothing revisits those rows. The same
  holds for deleting rows an older version writes or reads back, such as a retired job's ledger
  rows, which an older version enrols again.
- Changing what an existing value means without changing the schema. No tool can see this one.

To make a change overlap-safe, split it:

1. Expand: add the new column or table. The code writes both shapes and reads either.
2. Move the data in code, not in the migration: a scheduled job (`IScheduledJob`) that converts
   rows until none are left, so rows that an older version writes during an overlap are converted
   too.
3. Contract, in a later release: drop what nothing reads any more, with `[NotOverlapSafe]`.

A rewrite that has to be a migration is `[NotOverlapSafe]`. That is not a failure: it only means
that update stops the old version first.

## The reason

`[OverlapSafe]` takes an optional reason, `[NotOverlapSafe]` a required one. Both appear in
`migration-plan`, so write them for the operator who reads the plan: what the migration does to
the old version, in one sentence.

The guard reads the migration's class without the body of `Down` and without the string members and
helper methods only `Down` reads (`MigrationSourceFiles.UpAndItsSql`; the house style keeps SQL in
constants, and a property or a helper method may hold some), with their comments left out. The
write-back guard reads the same text. It asks for a reason on `[OverlapSafe]` when that text alters
a column, adds a constraint or a unique index, adds a required column with no default or a column
with a volatile default (fluent or raw), drops an index or a constraint, adds a trigger or replaces
a function, changes row level security on a table the migration did not create, or updates, deletes
or copies rows (raw `UPDATE … SET`, including `$"UPDATE {table} SET …"`, `DELETE FROM`, `TRUNCATE`,
`INSERT … SELECT`, `PagedTenantSql`, `UpdateData`, `DeleteData`).

It also asks when the migration runs SQL it cannot read as additive, or calls a helper (a method of
the migration's own, `ConcurrentIndexBuilder.BuildUnique`, any static call other than
`ConcurrentIndexBuilder.Build`). It reads a `migrationBuilder.Sql` whose argument is a literal, or a
constant that holds one, statement by statement, and passes it when each statement is one of: a
`CREATE TABLE`; `ENABLE` or `FORCE ROW LEVEL SECURITY`, `CREATE POLICY` or `DROP POLICY IF EXISTS`
on a table that the migration creates; a `CREATE INDEX` that is not unique, built `CONCURRENTLY`
or on a table that the migration creates; a `COMMENT ON`. Any other
statement, a dollar-quoted body (a function, a `DO` block) or an interpolated literal needs a
reason. So a migration that only adds a tenant table and its indexes needs none. The reason says why
an older version is unaffected, and it covers every operation of the migration that it can clear,
so a migration that does several such things says why for each.

No reason makes a removal, a rename or a type change safe: `[OverlapSafe("…")]` on a migration that
drops or renames a table, a column, a sequence, a function, a procedure, a trigger, a view, a type
or a schema (`DropColumn`, `DropSequence`, `ALTER TABLE t DROP x`, `DROP FUNCTION f`, …), moves a
table to another schema, drops a unique key (`DropUniqueConstraint`, `DropPrimaryKey`) or changes a
column's type (`AlterColumn` with a new `type`, `ALTER x TYPE …`) fails the guard.

## Work outside migrations

`DatabaseStartup.ApplyAsync` also reconciles the share policies, the tenant tables' storage
parameters and the team membership reasons from the code, and runs the passes that convert rows
into the format the build reads (`CredentialAtRestStartupTask`, `ConditionSchemaMigration`,
`MigrationSourceHashRewrite` and `KeyRingProtection`, which encrypts the stored Data Protection keys
when `DATA_PROTECTION_KEY` is set). `migrate` runs them with the migrations. They have no
declaration of their own, and `migration-plan` sees only migrations.

So a change to them ships with a migration (`dotnet ef migrations add`, empty when nothing in the
model changed), declared `[NotOverlapSafe("…")]`, or `[OverlapSafe("…")]` with why an older version
is unaffected. `DataPassPinTests` enforces this: it pins the condition schema version, the code of
the passes (comments and whitespace aside), the storage parameters and the share policy of each
tenant table, and fails until a change is appended to its `History` with a newer migration. The
migration also makes an older version that starts during the update leave the new policies and rows
alone: it finds a migration newer than itself. The membership reasons reconciler is not pinned; it
aligns rows by rules every version shares.

A new tenant table needs no migration for its share policy: no older version reads the table. It
adds one line, the table and its policy hash, to `SharePoliciesWhenAdded`, which the test prints;
the lines are in order, so two pull requests that each add a table change different lines. A
changed policy of a table already pinned, or a dropped table, is a `History` entry.

The migration a pin names must be new in the pull request that changes the pin. One that already
shipped has run on every instance of that release, so its declaration reaches no operator who
updates from there. The test checks only that it is newer than the pin before it; the reviewer checks
that it is new.

## What the guard proves, and what it does not

`MigrationOverlapDeclarationGuardTests` proves that every migration since the rule is declared,
that no migration declared safe contains a removal, a rename, a dropped unique key or a type change
in a form it recognises, and that one declared safe gives a reason when its `Up` does something else
the rule usually forbids, or runs SQL it cannot read as additive, or calls a helper.

It reads source text: the migration's class without `Down`. It does not run
SQL, and it does not check that a reason is true. It does not see:

- SQL that comes from outside the migration class, or that a helper builds at run time;
- a statement assembled from pieces in a form it does not match (a name in a variable, `EXECUTE`
  of a string built some other way); it matches `format('… %I …')`, `' || quote_ident(t) || '`,
  string concatenation and C#-escaped quotes;
- whether a `DropIndex`, a raw `DROP INDEX` or a `DROP CONSTRAINT` removes a unique one;
- a change of meaning that leaves the schema alone.

A declaration is the developer's promise, and a reviewer reads it like any other line of the
migration. If you are not sure, stop the old version first.

## The write-back effect

A migration that writes a table write-back sends also declares what it does to rows already sent
upstream (`[WriteBackEffect]`), whatever its overlap declaration. It is a separate question; see
[write-back-effect.md](write-back-effect.md).

## The overlap check in CI

The `migration-overlap` job (`e2e/scripts/migration-overlap.ts`, `pnpm e2e:overlap`) runs the
previous build of `main`, the `:develop` image, on a fresh database with data. It asks this
build's `migration-plan` what it would apply. Then it runs this build's `migrate` while the
previous image keeps serving, with a write and two reads through it every half second, and checks:

- that no request through the previous image failed before, during or after the step, and none
  took longer than 10 seconds (`E2E_OVERLAP_MAX_REQUEST_MS`). `migrate` waits 5 seconds for a lock
  at a time, and a request queued behind that wait ends late rather than failing;
- that at least one write through the previous image ended while `migrate` worked, from its first
  database session to its exit, so the traffic overlapped the step;
- the catalog: no table or column of the old schema is gone, none changed type (a longer
  `varchar` is allowed), none became `NOT NULL`, and no existing table gained a `NOT NULL` column
  without a default. New constraints and unique indexes on existing tables are printed, not failed;
- that everything the previous image wrote reads back unchanged through it;
- that this build starts with `PostgreSql__StartupMigrations=Verify` and reads it all back.

A finding fails the job only when the plan says every pending migration is overlap-safe. When a
pending migration is `unsafe` or `undeclared`, the update stops the old version first, so the job
prints its findings and passes. When nothing is pending against `:develop`, the job stops after
the plan. A manual run of the Tests workflow takes `overlap_previous_api_image`, an older
`main-<sha>` image, so the whole path can run against a real pending set.

What it proves: against the previous build of `main`, the schema after this build's migrations
still holds every column and table that build's model maps, with types and nullability it can
read and write, and that build's entries, treatments, alert rules, share settings, connector
settings and lab results still work while and after the step runs.

What it does not prove:

- **Rewrites.** It cannot see rows that the old version writes in the old shape after a backfill
  has passed them, or a value whose meaning changed. Those stay a review rule.
- **Every feature.** The catalog diff covers every table, but the requests reach only the features
  above. A new constraint that refuses a write the old version makes elsewhere goes unseen.
- **Older versions.** It runs `:develop`, the build just before. "Safe for every older version" is
  the declaration's promise, which the guard backs only for the forms of removal it recognises.
- **Load and locks.** Its traffic is light and reaches two tables. A lock held on a table it does not
  touch, or a stall shorter than its threshold, goes unseen.
- **The data passes in `DatabaseStartup.ApplyAsync`.** They run in `migrate`, so their effect on
  the tables it reads is checked. The plan sees them only through the migration that
  `DataPassPinTests` makes a change to them ship with.
