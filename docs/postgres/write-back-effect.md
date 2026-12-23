# Write-back effect of database steps

Write-back sends a person's change to a record up to Nightscout (or another upstream) when the person
makes it. A database step that is not a person's write (a migration's data pass, a startup data pass or
reconciler, a scheduled repair or merge job) emits no write-back event. A record write-back already
sent keeps the copy upstream holds; the two stay apart until someone edits the record again.

**Data passes never reach upstream.** That is the rule, and it is deliberate: a step that rewrites
rows is not a person's decision to change the upstream record. A later outbox is opened only for a
pass that changes insulin, carbs, time, duration or rate on rows already sent. None exists now.

## The declaration

A migration, an `IScheduledJob` or a startup data pass (a type `DatabaseStartup.Production` calls)
whose source writes a table that write-back sends carries
`[WriteBackEffect(WriteBackEffect.<Kind>, "reason")]`, one of:

| Kind | Meaning |
| --- | --- |
| `TouchesNoSentRow` | No row write-back sent is written. The reason says why: only rows of sources that are never sent, only rows the step creates, or only rows removed that upstream never held. |
| `ChangesSentRowsLocally` | Rows write-back sent change here and upstream keeps its copy. None of the fields is insulin, carbs, time, duration or rate. The reason names the fields. |
| `ChangesSentDoseOrTimeLocally` | As above, and a field is insulin, carbs, time, duration or rate. The reason names it. This is the kind a later outbox would send. |
| `ChangesIdentityKeepingUpstreamResolvable` | The identity of sent rows changes (`legacy_id`, `original_id`, a fingerprint) and write-back still finds the upstream copy by the old identity. The reason says how. |
| `LosesSentIdentity` | The identity of rows write-back may have sent changes and the old identity is not kept, so write-back can no longer find the upstream copy. The reason says what the step rewrites and cites the open issue as `#n`. |

`LosesSentIdentity` records a known gap. It is not a way out of the identity rule, and each use has an
open issue. The guard accepts it on a migration that writes an identity column, refuses it on one that
writes none, and requires `#n` in the reason. On a job or data pass it cannot see every identity write,
so it accepts the kind only for the jobs named in `MayLoseIdentity` in `WriteBackEffectJobGuardTests`, each
with its issue (today the profile id case job, #6165), and requires `#n` there too. A new job that changes an
identity keeps the old one resolvable instead; the list is not a place to join.

An empty reason fails the guard. The reason is for the reviewer, who reads it against the code.

## The identity rule

Write-back finds the upstream copy of a row by its legacy id, its Nightscout id and the fingerprints
it stored of what it sent or pulled. A step that writes one of those columns on rows that may have
been sent is `TouchesNoSentRow` or `ChangesIdentityKeepingUpstreamResolvable`. The guard refuses the
two local kinds for it. A step that changes an identity and loses the old one is `LosesSentIdentity`,
with its issue.

A system soft-delete of a spare copy (a duplicate, a retired row) stays local. Only a person's delete
is sent upstream.

## What the guard checks

`WriteBackEffectDeclarationGuardTests` (migrations after the baseline) and
`WriteBackEffectJobGuardTests` (jobs and startup data passes) read the sendable tables from the EF
model: the entities that implement `IWriteBackTracked` or `IWriteBackFingerprinted`, and the entities
behind the Nightscout profile and food documents that write-back upserts (`therapy_settings`, the four
schedule tables and `foods`, taken from `V3CollectionTables`). A table is "sendable" when write-back may
have sent a row of it. For the tables that keep `written_live` or a sent fingerprint, a row never written
live and carrying no fingerprint was never sent. The profile and food tables keep neither, so any row with
a legacy id that a person or a connector wrote live may have been sent, and a step is read as touching a
sent row unless its reason says why not.

A migration is read through `MigrationSourceFiles.UpAndItsSql`, the text both migration guards read: its
class without the body of `Down` and without the string members and helper methods only `Down` reads, so
the SQL of a constant, a property or a helper method is part of it. A job or data pass is read as its own
file, the files of its base classes, and the files of the classes it is handed or resolves: the types of
its constructor, of its `GetRequiredService` calls and of its static calls, as the class itself or, for
an interface, the classes that implement it, and the class declaring an extension method it calls on a
receiver (matched by the method's name). The database context is not read, since it names every table.
The data passes are the types `DatabaseStartup.Production` calls under `ProtectKeyRing` and
`RunDataPasses`; the reconcilers write policies, storage parameters and membership reasons, no record
table.

The connector poll services (`ConnectorBackgroundService<,>`, `NightscoutConnectorBackgroundService`,
`NocturneRemoteConnectorBackgroundService`) and the Nightscout import (`MigrationRunJob`) are not held to
the rule. They sync a source's records into the tenant and are not data passes; the echo rules
(`DecomposerBase`) govern how a pulled document meets a row write-back sent.

A statement that chains writes (a CTE whose `UPDATE` feeds another `UPDATE`, `INSERT`, `DELETE` or `MERGE`)
is read write by write, for the tables and for the identity columns each one sets.

The guard fails when a step writes a sendable table and has no declaration, when a reason is blank,
when a step that writes an identity column declares a local change, and when a step declares
`LosesSentIdentity` without citing an issue or, for a migration, without writing an identity column.

## What it cannot see

- A write more than one type away from a job (a job that calls a static helper that calls a
  repository, for instance), a write through a type the source only names in a string or a generic
  argument, and SQL built at run time. A job that declares a write the guard did not see is fine; the
  refold jobs and the sensor session jobs are declared though it does not see theirs.
- An extension method is followed by its name, one level, to every static class that declares a method of
  that name with a `this` parameter; a name another type shares adds that type's file too. A write through a
  receiver whose method is not an extension, through a member of a C# 14 `extension(...)` block, or through an
  extension that itself calls into another type, is not seen.
- A `DbSet` is matched through any receiver (`db.Boluses`, `unit.Context.Boluses`), so a property of
  another type with a sendable `DbSet`'s name in a source that also saves reads as a write.
- SQL a step assembles at run time. `LegacyIdCaseBackfill`, which `LegacyIdCaseBackfillJob` runs, builds
  `"UPDATE " + name + " SET " + column + " = lower(...)"`: the job reads as a write through the sendable
  entity names its service file holds, and its identity write is not seen. It is declared by hand.
- Whether a declared reason is true, or the kind fits it. The reviewer checks.
- In a migration, a write through a helper outside the migration's class, and an identity changed by a
  `DELETE` and a re-insert. A write whose table is not a literal name is read as a write of a sendable table.
- An identity written by a class a job only calls into: that file reports its writes and no identity,
  since it may write the id in a method the job does not call. A migration and the job's own file
  are read for an identity write; the files of the services it resolves or is handed, a class it calls
  statically, a base class and an extension method's class are not.
- A write of a table that holds the sent rows' parts (`treatment_foods` and the like) that is not
  itself sendable.
