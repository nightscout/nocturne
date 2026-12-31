using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Batch insert for one record type, deduplicated by the repository's own key.
/// Separate from <see cref="ILegacyKeyedRepository{TRecord}"/> because
/// <see cref="Nocturne.Core.Models.V4.DeviceStatusExtras"/>,
/// <see cref="Nocturne.Core.Models.V4.BasalInjection"/> and
/// <see cref="Nocturne.Core.Models.V4.TempBasal"/> take bulk writes without carrying the full
/// legacy-keyed surface.
/// </summary>
/// <typeparam name="TRecord">The record type stored by this repository.</typeparam>
public interface IBulkCreateRepository<TRecord>
{
    /// <returns>
    /// The written records with server-assigned fields populated, as a <see cref="BulkWrite{TRecord}"/>
    /// carrying how many records were withheld because the user had deleted them.
    /// </returns>
    Task<BulkWrite<TRecord>> BulkCreateAsync(
        IEnumerable<TRecord> records, WriteOrigin origin, CancellationToken ct = default);
}

/// <summary>
/// Batch create-or-update for one record type: the batch twin of looking a record up by its
/// <see cref="IV4Record.LegacyId"/> and then updating the stored row or creating a new one, which
/// is what the decomposers' single-record path does.
/// </summary>
/// <typeparam name="TRecord">The record type stored by this repository.</typeparam>
public interface IBulkUpsertRepository<TRecord>
{
    /// <summary>
    /// Updates in place every record whose legacy id a live stored row carries, and writes the rest
    /// as <see cref="IBulkCreateRepository{TRecord}.BulkCreateAsync"/> would, in one transaction. A
    /// legacy id repeated in the batch keeps its last record. A stored device attribution survives
    /// an update whose record carries none.
    /// </summary>
    /// <returns>
    /// The stored records, with <see cref="BulkWrite{TRecord}.Updated"/> naming those that updated
    /// a stored row and <see cref="BulkWrite{TRecord}.Unchanged"/> those whose row already held them,
    /// and how many were withheld because the user had deleted them.
    /// </returns>
    Task<BulkWrite<TRecord>> BulkUpsertAsync(
        IEnumerable<TRecord> records, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="BulkUpsertAsync"/>, once the live rows of <paramref name="replaced"/> are soft-deleted in
    /// the same transaction, so a record may take a sync key one of them holds, and a refused write leaves
    /// them live. The delete is the system's, so a later upload may write the rows again, but for those
    /// <see cref="ReplacedRecords.AsWriter"/> names.
    /// </summary>
    /// <inheritdoc cref="BulkUpsertAsync" path="/returns"/>
    Task<BulkWrite<TRecord>> BulkUpsertReplacingAsync(
        IEnumerable<TRecord> records, IReadOnlyList<ReplacedRecords> replaced, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// The ones of <paramref name="records"/> whose upsert the caller's 24 hour history clamp refuses: each would move a
    /// stored row the clamp hides into the window. None for a caller it does not limit.
    /// </summary>
    /// <remarks>
    /// For a caller that writes one upload to more than one table, so the refusal is known before the first write.
    /// The upsert refuses such a record whether or not it was asked.
    /// </remarks>
    /// <param name="records">The records about to be written.</param>
    /// <param name="replaced">The rows <see cref="BulkUpsertReplacingAsync"/> deletes first, which refuse nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IEnumerable<TRecord>> FindRefusedMovesAsync(
        IReadOnlyCollection<TRecord> records, IReadOnlyList<ReplacedRecords> replaced, CancellationToken ct = default);
}

/// <summary>
/// The live rows stored under <paramref name="LegacyIds"/> that a write takes the place of
/// (<see cref="IBulkUpsertRepository{TRecord}.BulkUpsertReplacingAsync"/>), deleted for <paramref name="Reason"/>.
/// </summary>
/// <param name="LegacyIds">The legacy ids of the rows the write replaces.</param>
/// <param name="Reason">The reason the audit log records for the delete.</param>
/// <param name="WithCopies">Whether the copies deduplication linked the rows to go with them, or one is promoted.</param>
/// <param name="AsWriter">Whether the delete is attributed to the scope's writer, so a user's stops a re-sync of the rows.</param>
/// <param name="Kept">The ids of rows the delete leaves, even as copies of the rows it takes.</param>
public sealed record ReplacedRecords(string[] LegacyIds, string Reason, bool WithCopies, bool AsWriter, IReadOnlyCollection<Guid> Kept);

/// <summary>
/// One record's outcome from <see cref="ILegacyKeyedRepository{TRecord}.BulkUpsertByLegacyIdAsync"/>:
/// the persisted record and what the write did to its row.
/// </summary>
/// <typeparam name="TRecord">The V4 record type.</typeparam>
public sealed record LegacyUpsert<TRecord>(TRecord Record, UpsertOutcome Outcome);

/// <summary>What an upsert did to a record's row.</summary>
public enum UpsertOutcome
{
    /// <summary>No stored row carried the record, so one was inserted.</summary>
    Created,

    /// <summary>The stored row was rewritten with what the record carries.</summary>
    Updated,

    /// <summary>The stored row already held what the record carries, so nothing was written.</summary>
    Unchanged,
}

/// <summary>
/// A stored row's legacy id and the correlation id it carries, from
/// <see cref="ILegacyKeyedRepository{TRecord}.GetCorrelationIdsByLegacyIdAsync"/>.
/// </summary>
public sealed record LegacyCorrelation(string LegacyId, Guid CorrelationId);

/// <summary>
/// A stored legacy id and the 24-hex id a record keyed by it goes out on the wire under, from
/// <see cref="ILegacyKeyedRepository{TRecord}.ResolveUuidLegacyIdsAsync"/>,
/// <see cref="ILegacyKeyedRepository{TRecord}.ResolveHashedLegacyIdsAsync"/> and
/// <see cref="ILegacyKeyedRepository{TRecord}.ResolveKeyedOwnIdsAsync"/>.
/// </summary>
public sealed record WireLegacyId(string WireId, string LegacyId);

/// <summary>
/// An id that names a stored record with no legacy id by its own uuid
/// (<see cref="MongoObjectId.TryGetOwnIdRange"/>), from
/// <see cref="ILegacyKeyedRepository{TRecord}.FindUnkeyedOwnIdsAsync"/>, and whether Nightscout
/// write-back may have sent that record upstream, as
/// <see cref="ILegacyKeyedRepository{TRecord}.GetLegacyIdsWriteBackMaySendAsync"/> decides it, with
/// what <see cref="WriteBackSendable"/> carries for it.
/// </summary>
public sealed record UnkeyedOwnId(
    string WireId, bool WriteBackMaySend, string? DataSource = null, string? SentFingerprint = null, bool Live = true, StoredAt? Row = null);

/// <summary>The row a write-back lookup read.</summary>
/// <param name="Id">The row's own id, which an earlier write-back may have sent the record as.</param>
/// <param name="At">The time the record is stored at.</param>
public sealed record StoredAt(Guid Id, DateTime At);

/// <summary>
/// A legacy id held by a record Nightscout write-back may have sent upstream, from
/// <see cref="ILegacyKeyedRepository{TRecord}.GetLegacyIdsWriteBackMaySendAsync"/>.
/// </summary>
/// <param name="LegacyId">The legacy id the record is stored under.</param>
/// <param name="DataSource">The record's <see cref="IV4Record.DataSource"/>, which an upstream edit applied to it keeps.</param>
/// <param name="SentFingerprint">
/// The documents of the record a pull may bring back as an echo, in the list
/// <see cref="WriteBackFingerprint.Stored"/> describes (<see cref="Treatments.IWriteBackSentRecords"/>),
/// or null where the table keeps none or the record was written back before they were kept.
/// </param>
/// <param name="Live">
/// Whether the row is live rather than the user's deletion. A deletion keeps what was sent before it,
/// which no longer describes the record once a live row of it is sent again.
/// </param>
/// <param name="Row">The row, or null from a lookup that does not name it.</param>
/// <param name="Swept">
/// Whether the system deleted the row, as it does when a connector or an app takes the record back. Such a row holds
/// nothing against a new record, so it says only that upstream may still hold what was sent of the old one.
/// </param>
public sealed record WriteBackSendable(
    string LegacyId, string? DataSource, string? SentFingerprint, bool Live = true, StoredAt? Row = null, bool Swept = false);

/// <summary>
/// A V4 repository addressable by the legacy MongoDB <c>_id</c> its records were decomposed from.
/// This is the surface the decomposers upsert through, a batch at a time
/// (<see cref="BulkUpsertByLegacyIdAsync"/> or <see cref="IBulkUpsertRepository{TRecord}.BulkUpsertAsync"/>).
/// </summary>
/// <typeparam name="TRecord">The V4 record type stored by this repository.</typeparam>
public interface ILegacyKeyedRepository<TRecord>
    : IV4Repository<TRecord>, IBulkCreateRepository<TRecord>, IBulkUpsertRepository<TRecord>
    where TRecord : class, IV4Record
{
    /// <summary>
    /// Create-or-update every record under its <see cref="IV4Record.LegacyId"/> in one context: one
    /// query for the stored rows, one for the identities that block re-creation, one save. A stored
    /// row is updated in place (its <see cref="IV4Record.Id"/> is written back onto the record); a
    /// record with no stored row is inserted; a record whose identity is held by a row the user
    /// deleted is dropped, absent from the outcomes and counted in
    /// <see cref="LegacyUpsertBatch{TRecord}.SkippedDeleted"/>. Records without a legacy id are ignored, and a
    /// legacy id repeated in the batch keeps its last record.
    /// </summary>
    /// <remarks>
    /// The legacy id is the only identity this method matches on. The types whose creates upsert on a
    /// sync key (sensor glucose, boluses, carb intakes, the device-status snapshots) do not support it
    /// and throw <see cref="NotSupportedException"/>; their batch path is
    /// <see cref="IBulkUpsertRepository{TRecord}.BulkUpsertAsync"/>, which matches the legacy id
    /// first and the sync key after.
    /// <paramref name="preserveStoredCorrelationId"/> lets a stored, non-empty correlation id outlive the record's
    /// own. Only an anchor record whose group is then stamped from what it reads back may ask for this.
    /// </remarks>
    /// <returns>The outcomes keyed by legacy id, and the count withheld.</returns>
    Task<LegacyUpsertBatch<TRecord>> BulkUpsertByLegacyIdAsync(
        IReadOnlyList<TRecord> records,
        WriteOrigin origin,
        bool preserveStoredCorrelationId = false,
        CancellationToken ct = default);

    Task<TRecord?> GetByLegacyIdAsync(string legacyId, CancellationToken ct = default);

    /// <summary>
    /// Every record stored under any of <paramref name="legacyIds"/>, in one query, under the same
    /// soft-delete visibility as <see cref="GetByLegacyIdAsync"/>.
    /// </summary>
    Task<IEnumerable<TRecord>> GetByLegacyIdsAsync(IEnumerable<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The record whose UUID <see cref="IV4Record.LegacyId"/> <see cref="Nocturne.Core.Models.MongoObjectId.Coerce"/>
    /// turns into <paramref name="objectId"/>, its 24-hex prefix: the id a legacy create echoed
    /// before it returned the stored record's own, which clients such as Loop cache and send back
    /// on later edits and deletes.
    /// </summary>
    /// <remarks>
    /// Index range lookups over the dashed and dashless forms, each in lower and upper case. A UUID
    /// stored in mixed case is not found.
    /// </remarks>
    Task<TRecord?> GetByLegacyIdUuidPrefixAsync(string objectId, CancellationToken ct = default);

    /// <summary>
    /// Every record one of <paramref name="objectIds"/> names by <see cref="GetByLegacyIdAsync"/>,
    /// <see cref="IV4Repository{T}.GetByGuidRangeAsync"/> over the uuids its prefix covers, or
    /// <see cref="GetByLegacyIdUuidPrefixAsync"/>, in one query per <c>ServedIdsPerStatement</c> ids.
    /// Which record each id resolves to is left to the caller.
    /// </summary>
    Task<IReadOnlyList<TRecord>> GetByServedIdsAsync(IReadOnlyCollection<string> objectIds, CancellationToken ct = default);

    /// <summary>
    /// The record whose non-UUID <see cref="IV4Record.LegacyId"/> <see cref="Nocturne.Core.Models.MongoObjectId.Coerce"/>
    /// hashes into <paramref name="objectId"/>, the other shape of echoed id
    /// <see cref="GetByLegacyIdUuidPrefixAsync"/> describes.
    /// </summary>
    /// <remarks>
    /// On a table that stores no hash, and on any until <see cref="IWireHashBackfill"/> has walked the tenant, a scan that
    /// hashes every row, so it belongs behind every other lookup.
    /// </remarks>
    Task<TRecord?> GetByLegacyIdHashAsync(string objectId, CancellationToken ct = default);

    /// <summary>
    /// The deleted records that answer to <paramref name="id"/> under any key the lookups above
    /// resolve: their own id, the 24-hex prefix of that id, their legacy id, or the echo of a legacy id
    /// (<see cref="GetByLegacyIdUuidPrefixAsync"/>, <see cref="GetByLegacyIdHashAsync"/>), or, on a type
    /// keyed on a sync identifier, that identifier whatever its data source. Each says whether the
    /// user deleted it or the system swept it.
    /// </summary>
    Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Records whose server write stamp (<see cref="IV4Record.ModifiedAt"/>, reported as
    /// <c>srvModified</c>) falls after <paramref name="cursorMills"/>, oldest first, as one history
    /// page that ends on a millisecond boundary and so may exceed <paramref name="limit"/>. Deleted
    /// records are included, stamped with their delete (<see cref="HistoryRecord{T}"/>).
    /// </summary>
    Task<IReadOnlyList<HistoryRecord<TRecord>>> GetModifiedSinceAsync(long cursorMills, int limit, CancellationToken ct = default);

    /// <summary>
    /// <see cref="IV4Repository{T}.GetAsync"/> over the rows stored deleted as well as the live ones, with
    /// the same window, source, duplicate rule and order: one row per dose, a deleted one flagged
    /// (<see cref="HistoryRecord{T}"/>). A deleted copy that another copy stands in for is not listed.
    /// </summary>
    Task<IReadOnlyList<HistoryRecord<TRecord>>> GetIncludingDeletedAsync(
        DateTime? from, DateTime? to, string? source, int limit, bool descending, CancellationToken ct = default);

    /// <summary>
    /// The stored, non-empty correlation id of each live row carrying one of
    /// <paramref name="legacyIds"/>, under the same soft-delete visibility as
    /// <see cref="GetByLegacyIdAsync"/>. A legacy id with no such row is absent. A row the caller's
    /// history clamp hides is read too, so an id may be written onto its group, never answered.
    /// </summary>
    Task<IEnumerable<LegacyCorrelation>> GetCorrelationIdsByLegacyIdAsync(
        IEnumerable<string> legacyIds, CancellationToken ct = default);

    /// <inheritdoc cref="IFingerprintedLegacyKeys.GetHeldLegacyIdsAsync"/>
    Task<HeldLegacyIds> GetHeldLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>The ids among <paramref name="legacyIds"/> a deleted row is stored under, whoever deleted it.</summary>
    Task<IReadOnlySet<string>> GetDeletedLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// Stores <paramref name="records"/> as rows already deleted, in one save: nothing reads them live,
    /// and nothing a live write sets off (deduplication, a change broadcast) runs for them. The rows
    /// are a system delete whatever the scope's audit actor, so a later upload of their ids writes them
    /// again.
    /// </summary>
    Task StoreDeletedAsync(IReadOnlyCollection<TRecord> records, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="legacyIds"/> held, as <see cref="GetHeldLegacyIdsAsync"/> holds
    /// them, by a record Nightscout write-back may have sent upstream: one that keeps what was sent, or,
    /// from before that was kept, one written live whose <see cref="IV4Record.DataSource"/> is not
    /// <paramref name="skippedSource"/>. A record only ever written by an import (a Nightscout migration,
    /// a connector's initial backfill) was never offered to write-back. A live record governs over
    /// the user's deletion of the same id, and the latest of several deletions governs over the rest. An id that no record
    /// holds is among them too while a row the system deleted keeps what was sent of it
    /// (<see cref="WriteBackSendable.Swept"/>), but not a row of <paramref name="skippedSource"/>: upstream had that
    /// record itself, and serves it again when it is there again.
    /// </summary>
    Task<IEnumerable<WriteBackSendable>> GetLegacyIdsWriteBackMaySendAsync(
        IReadOnlyCollection<string> legacyIds, string skippedSource, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="ids"/> that name a stored record with no legacy id, live or
    /// deleted, by <see cref="MongoObjectId.TryGetOwnIdRange"/>: the read-only half of
    /// <see cref="AdoptOwnIdsAsync"/>, which may then give each record that id. An id a live record
    /// already carries as its legacy id is left out, as <see cref="AdoptOwnIdsAsync"/> leaves it. A record is
    /// answered once for each of its names among <paramref name="ids"/>. <paramref name="skippedSource"/> is the
    /// source whose rows that keep nothing were never sent, as in <see cref="GetLegacyIdsWriteBackMaySendAsync"/>.
    /// </summary>
    Task<IEnumerable<UnkeyedOwnId>> FindUnkeyedOwnIdsAsync(
        IReadOnlyCollection<string> ids, string skippedSource, CancellationToken ct = default);

    /// <summary>
    /// Gives each stored record that has no legacy id, live or deleted, the id among
    /// <paramref name="ids"/> that names it by <see cref="MongoObjectId.TryGetOwnIdRange"/>, as its
    /// legacy id.
    /// </summary>
    /// <remarks>
    /// Such a record goes out on the wire, and to an upstream Nightscout through write-back, under
    /// its own uuid or that uuid's 24-hex prefix. Every ingest path matches a returning record by
    /// legacy id alone, so without this the copy a pull brings back is stored a second time, and the
    /// copy of a record the user deleted is stored again. Once adopted, the legacy id updates the live
    /// record in place and the user's deletion holds it off. An id a live record already carries as
    /// its legacy id is left alone: that record is the match.
    /// </remarks>
    /// <returns>The records that took an id, carrying it.</returns>
    Task<IEnumerable<TRecord>> AdoptOwnIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// Gives each stored record that has no legacy id, live or deleted, and carries one of the
    /// correlation ids in <paramref name="legacyIdByCorrelation"/>, the legacy id that correlation id
    /// maps to: the siblings of a group whose anchor took its id through <see cref="AdoptOwnIdsAsync"/>.
    /// </summary>
    /// <returns>How many records took an id.</returns>
    Task<int> AdoptLegacyIdsByCorrelationAsync(
        IReadOnlyDictionary<Guid, string> legacyIdByCorrelation, CancellationToken ct = default);

    /// <summary>
    /// The stored legacy ids, live or deleted, that are uuids whose 24-hex prefix
    /// (<see cref="MongoObjectId.FromGuid"/>) is one of <paramref name="ids"/>, each paired with that
    /// prefix.
    /// </summary>
    /// <remarks>
    /// Write-back sends a uuid-shaped legacy id upstream as that prefix, the only id form an AAPS
    /// client reading the upstream instance accepts, so the copy a pull brings back names the record
    /// by the prefix rather than by its legacy id. A caller rewrites the incoming id to the legacy id
    /// before its legacy-id upsert, which then matches the record, or finds the user's deletion.
    /// </remarks>
    Task<IEnumerable<WireLegacyId>> ResolveUuidLegacyIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// The legacy ids, live or deleted, whose hash (<see cref="MongoObjectId.HashOf"/>) is one of <paramref name="ids"/>, each paired with it.
    /// </summary>
    /// <remarks>
    /// Treatment write-back sends such a legacy id upstream as that hash, as <c>_id</c> and
    /// <c>identifier</c> alike, so the copy a pull brings back names the record by the hash alone. The hash is stored
    /// beside the key, so the record is found whatever time its copy was moved to. A record stored before the hash was
    /// kept is found only when it is timed within <paramref name="from"/> and <paramref name="to"/>, until its hash is
    /// filled in. Only the tables a treatment is stored in keep one; a record of any other table is always found by its time.
    /// </remarks>
    Task<IEnumerable<WireLegacyId>> ResolveHashedLegacyIdsAsync(
        IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="ResolveHashedLegacyIdsAsync"/>, for the carbs write-back splits off a meal stored
    /// as one record (<see cref="PreBolusSplit.ForWriteBack"/>): the legacy ids, of any shape, whose
    /// <see cref="PreBolusSplit.WriteBackCarbsId"/> hashes to one of <paramref name="ids"/>.
    /// </summary>
    Task<IEnumerable<WireLegacyId>> ResolvePreBolusCarbsLegacyIdsAsync(
        IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The stored legacy ids, live or deleted, of the records that carry one and whose own uuid, in
    /// canonical form or as its 24-hex prefix (<see cref="MongoObjectId.TryGetOwnIdRange"/>), is one
    /// of <paramref name="ids"/>, each paired with that id.
    /// </summary>
    /// <remarks>
    /// The v1 and v3 reads serve a treatment under its uuid's prefix whatever its legacy id, and
    /// treatment write-back sent edits under the id they were served by: the full uuid up to v0.2.3,
    /// its prefix from v0.2.4. A copy upstream may name the record by either.
    /// </remarks>
    Task<IEnumerable<WireLegacyId>> ResolveKeyedOwnIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteByLegacyIdAsync(string legacyId, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Deletes the live records stored under <paramref name="legacyIds"/> or with <paramref name="ids"/>,
    /// which their client sent again with <c>isValid: false</c>, and broadcasts their delete. A copy
    /// another source reported, which deduplication linked to a deleted record, is promoted in its place
    /// rather than deleted: that source still reports the record.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> InvalidateAsync(
        IReadOnlyCollection<string> legacyIds, IReadOnlyCollection<Guid> ids, WriteOrigin origin,
        CancellationToken ct = default);

    /// <summary>
    /// Deletes <paramref name="source"/>'s live records stored under <paramref name="legacyIds"/>, which
    /// that source no longer holds, and broadcasts their delete. Other sources' records are left alone,
    /// and a copy deduplication linked to a deleted record is promoted in its place, as
    /// <see cref="InvalidateAsync"/> promotes one.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// The live records of <paramref name="source"/> stored under a legacy id and timed at or before
    /// <paramref name="notAfter"/>, or all of them when it is null, newest first and at most <paramref name="limit"/>.
    /// </summary>
    /// <param name="source">The source whose records are read.</param>
    /// <param name="notAfter">The newest time read, or null for no bound.</param>
    /// <param name="limit">The most records read.</param>
    /// <param name="auditedSince">
    /// The earliest time from which the mutation audit log is complete, or null when it is never purged. In a table
    /// that has no marks, or whose marks do not name every edit (<see cref="IPartlyMarkedEdits"/>), a record changed since
    /// it was stored, and stored before that, reads as edited: the log can no longer tell.
    /// </param>
    /// <param name="ct">Cancels the read.</param>
    Task<IReadOnlyList<CopiedRecord>> GetNewestCopiedAsync(
        string source, DateTime? notAfter, int limit, DateTime? auditedSince, CancellationToken ct = default);

    /// <summary>
    /// The records of <paramref name="source"/> from <paramref name="from"/> to <paramref name="to"/> that a person
    /// edited or deleted, by legacy id, each with its time.
    /// </summary>
    /// <inheritdoc cref="GetNewestCopiedAsync" path="/param[@name='auditedSince']"/>
    Task<IReadOnlyDictionary<string, DateTime>> GetChangedByPersonAsync(
        string source, DateTime from, DateTime to, DateTime? auditedSince, CancellationToken ct = default);

    /// <summary>
    /// Those of <paramref name="legacyIds"/> whose live record of <paramref name="source"/> may hold an edit of a person
    /// that no mark names, so that a write by the marks could undo it.
    /// </summary>
    /// <inheritdoc cref="GetNewestCopiedAsync" path="/param[@name='auditedSince']"/>
    Task<IReadOnlySet<string>> GetUnmarkedEditsAsync(
        string source, IReadOnlyCollection<string> legacyIds, DateTime? auditedSince, CancellationToken ct = default);

    /// <summary>
    /// The records of <paramref name="source"/>, stored from <paramref name="storedSince"/> on, whose time a person
    /// changed, by legacy id, each with the time it was stored with, as long as the audit log holds it. Those a person
    /// deleted later too.
    /// </summary>
    /// <inheritdoc cref="GetNewestCopiedAsync" path="/param[@name='auditedSince']"/>
    Task<IReadOnlyDictionary<string, DateTime>> GetMovedByPersonAsync(
        string source, DateTime storedSince, DateTime? auditedSince, CancellationToken ct = default);

    /// <summary>As <see cref="DeleteFromSourceAsync"/>, but a record a person edited stays.</summary>
    /// <inheritdoc cref="GetNewestCopiedAsync" path="/param[@name='auditedSince']"/>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteUneditedFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, DateTime? auditedSince, WriteOrigin origin,
        CancellationToken ct = default);
}
