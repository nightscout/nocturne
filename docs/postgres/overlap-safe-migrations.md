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

- A new table.
- A new nullable column, or a new column with a constant or stable default (`defaultValue`, or
  `defaultValueSql` such as `false` or `now()`). An older version does not name it, and its inserts
  get the default. A volatile default (`gen_random_uuid()`, `clock_timestamp()`) is evaluated for
  every existing row, which rewrites the table under a lock that stops an older version's reads and
  writes until it is done.
- An index built with `ConcurrentIndexBuilder.Build` (with a reason: it is a helper call).
- A dropped index that is not unique (with a reason). An older version's `ON CONFLICT` can need a
  unique one, and the guard cannot tell the two apart on a `DropIndex`, so it asks.
- A wider `varchar` (`varchar(16)` to `varchar(64)`, or to `text`), with a reason. PostgreSQL makes
  that change in the catalog alone.

Not safe (`[NotOverlapSafe("…")]`):

- Dropping or renaming a table or a column, even one that the previous version no longer uses.
  An older version can still map it, and its every read of that entity fails. The guard refuses
  `[OverlapSafe]` on a drop or a rename whatever the reason. The update that applies it stops the
  old version first, for a few seconds.
- A new `NOT NULL` column without a default, a new check, foreign key or unique constraint, or any
  other change of a column's type. An older version's inserts can fail, and most type changes
  rewrite the table under a lock. The guard refuses `[OverlapSafe]` on a type change it cannot read
  as a wider `varchar`, whatever the reason.
- A new or changed RLS policy, or row level security turned on. A stricter `USING` hides rows from
  an older version, and a stricter `WITH CHECK` refuses its writes.
- A dropped unique index, unique constraint or primary key. An older version's `ON CONFLICT` then
  fails, so its inserts fail.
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

The guard asks for a reason on `[OverlapSafe]` when the migration's `Up` alters a column, adds a
constraint or a unique index, adds a required column with no default or a column with a volatile
default, drops an index or a key, adds a trigger or replaces a function, changes a policy, updates,
deletes or copies rows (raw `UPDATE … SET`, including `$"UPDATE {table} SET …"`, `DELETE FROM`,
`TRUNCATE`, `INSERT … SELECT`, `PagedTenantSql`), and whenever it runs raw SQL
(`migrationBuilder.Sql`) or calls a helper (`ConcurrentIndexBuilder.Build`, a method of the
migration's own). It does not read raw SQL closely enough to clear it, so it fails closed. The reason
says why an older version is unaffected. The match is syntactic and reports more than it must, on
purpose: the reason is for the reviewer.

No reason makes a removal, a rename or a type change safe: `[OverlapSafe("…")]` on a migration that
drops or renames a table or a column (`DropColumn`, `ALTER TABLE t DROP x`, …) or changes a column's
type (`AlterColumn` with a new `type`, `ALTER x TYPE …`) fails the guard.

## Work outside migrations

`DatabaseStartup.ApplyAsync` also reconciles the share policies, the tenant tables' storage
parameters and the team membership reasons from the code, and runs the passes that convert rows
into the format the build reads (`CredentialAtRestStartupTask`, `ConditionSchemaMigration`).
`migrate` runs them with the migrations. They have no declaration of their own, and
`migration-plan` sees only migrations.

So a change to them ships with a migration (`dotnet ef migrations add`, empty when nothing in the
model changed), declared `[NotOverlapSafe("…")]`, or `[OverlapSafe("…")]` with why an older version
is unaffected. `DataPassPinTests` enforces this: it pins the condition schema version, the code of
the two passes (comments and whitespace aside), the share-policy SQL and the storage parameters,
each with the migration that shipped it, and fails until a change names a newer migration. The
migration also makes an older version that starts during the update leave the new policies and rows
alone: it finds a migration it does not know. The membership reasons reconciler is not pinned; it
aligns rows by rules every version shares.

## What the guard proves, and what it does not

`MigrationOverlapDeclarationGuardTests` proves that every migration since the rule is declared,
that no migration declared safe drops, renames or retypes a table or a column, and that one declared
safe gives a reason when its `Up` does something the rule usually forbids, runs SQL or calls a
helper. It reads source text. It does not run SQL, and it does not check that a reason is true. It
does not see SQL that `Up` builds outside its own body, a removal spelled in a way it does not match,
or a change of meaning. A declaration is the developer's promise, and a reviewer reads it like any
other line of the migration.
