using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// The tables a legacy treatment decomposes into, each row keyed by the treatment's id as its
/// <see cref="ILegacyIdentified.LegacyId"/>. Deletes go through the audited soft-delete path: a
/// user-issued one is attributed, and blocks a later connector resync from re-creating the row
/// (<see cref="SoftDeleteDedupExtensions"/>).
/// </summary>
/// <remarks>
/// Public only because the treatment delete paths still build their queries in the host, over
/// <c>LegacyTreatmentTables</c>. Only the treatment decomposer may use it
/// (<c>DecomposedTreatmentTablesGuardTests</c>).
/// </remarks>
public static class DecomposedTreatmentTables
{
    /// <summary>
    /// Those of <paramref name="spans"/> that are in a category a person gave them
    /// (<see cref="StateSpanRepository.InACategoryOfAPersonAsync"/>). A delete for a source that takes its records back spares
    /// them, and reads them once they are locked (<see cref="LockSpansAsync"/>).
    /// </summary>
    public static async Task<Guid[]> SpansMovedByAPersonAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> spans, CancellationToken ct) =>
        [.. await StateSpanRepository.InACategoryOfAPersonAsync(db, await spans.Select(s => s.Id).ToArrayAsync(ct), ct)];

    /// <summary>
    /// Locks the live spans stored under <paramref name="legacyIds"/>, and the copies deduplicated with them, to the
    /// commit, and returns those that are no treatment's, since a person moved them out of
    /// <see cref="DecomposedTreatmentKeys.TreatmentSpanCategories"/>. A delete of the treatments' spans runs
    /// after it, in the same transaction, and spares them.
    /// </summary>
    /// <remarks>Past the writer's history clamp, which can hide a copy the delete takes, and links before rows, as every delete locks them.</remarks>
    public static Task<Guid[]> LockSpansAsync(NocturneDbContext db, string[] legacyIds, CancellationToken ct)
    {
        var forms = LegacyIdCase.LookupForms(legacyIds);
        string[] categories = [.. DecomposedTreatmentKeys.TreatmentSpanCategories];
        return db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                await db.PlanForEachArrayAsync(legacyIds.Length, token);
                var named = await db.StateSpans.Where(s => s.LegacyId != null && forms.Contains(s.LegacyId)).Select(s => s.Id).ToArrayAsync(token);
                if (named.Length == 0)
                    return [];

                await DuplicateGroupPrimaries.LockGroupsOfAsync(db, RecordType.StateSpan, named, token);
                Guid[] ids = [.. named, .. await DuplicateGroupPrimaries.GroupMatesAsync(db, RecordType.StateSpan, named, token)];
                await db.PlanForEachArrayAsync(ids.Length, token);
                await StateSpanRepository.LockRowsAsync(db, ids, token);
                return await db.StateSpans.Where(s => ids.Contains(s.Id) && !categories.Contains(s.Category)).Select(s => s.Id).ToArrayAsync(token);
            }, ct);
    }

    public static IReadOnlyList<DecomposedTreatmentTable> All { get; } =
    [
        Table<Bolus, BolusEntity>(db => db.Boluses, ObservationWindow.InWindow, BolusMapper.ToEntity, BolusMapper.ToDomainModel),
        Table<TempBasal, TempBasalEntity>(db => db.TempBasals, ObservationWindow.InWindow, TempBasalMapper.ToEntity, TempBasalMapper.ToDomainModel),
        Table<CarbIntake, CarbIntakeEntity>(db => db.CarbIntakes, ObservationWindow.InWindow, CarbIntakeMapper.ToEntity, CarbIntakeMapper.ToDomainModel),
        Table<BGCheck, BGCheckEntity>(db => db.BGChecks, ObservationWindow.InWindow, BGCheckMapper.ToEntity, BGCheckMapper.ToDomainModel),
        Table<Note, NoteEntity>(db => db.Notes, ObservationWindow.InWindow, NoteMapper.ToEntity, NoteMapper.ToDomainModel),
        Table<DeviceEvent, DeviceEventEntity>(
            db => db.DeviceEvents, ObservationWindow.InWindow, DeviceEventMapper.ToEntity, DeviceEventMapper.ToDomainModel, DeviceEventRepository.PersonsDeletesOfAsync),
        Table<BolusCalculation, BolusCalculationEntity>(db => db.BolusCalculations, ObservationWindow.InWindow, BolusCalculationMapper.ToEntity, BolusCalculationMapper.ToDomainModel),
        Table<ProfileActivation, ProfileActivationEntity>(db => db.ProfileActivations, ServedInWindow, ProfileActivationMapper.ToEntity, ProfileActivationMapper.ToDomainModel),
    ];

    private static DecomposedTreatmentTable<TEntity> Table<TModel, TEntity>(
        Func<NocturneDbContext, DbSet<TEntity>> rowsOf,
        Func<IQueryable<TEntity>, DateTime?, DateTime?, IQueryable<TEntity>> inWindow,
        Func<TModel, TEntity> toEntity,
        Func<TEntity, TModel> toModel,
        Func<NocturneDbContext, IQueryable<TEntity>, CancellationToken, Task<IReadOnlyList<(IQueryable<TEntity> Rows, DuplicateDelete Duplicates)>>>? personsDelete = null)
        where TModel : IV4Record
        where TEntity : class, IV4TimeSeriesEntity, IAuditable, IUpstreamFingerprinted, IWriteBackSent, ISystemTimestamped, IWireHashedKey, IWriterStamped
        => new(typeof(TModel), rowsOf, inWindow, record => toEntity((TModel)record), row => toModel(row), personsDelete);

    /// <summary>
    /// Whether a write under <paramref name="stored"/>'s legacy id is the record the row holds: what a
    /// decomposed treatment's repository answers for <see cref="V4RepositoryBase{TModel, TEntity}.UpdatesStored"/>.
    /// </summary>
    /// <remarks>
    /// A synthetic id stored before client ids were hashed is shared by every client record with its
    /// content (<see cref="TreatmentClientId.IsDifferentRecord"/>). A write of another client record there
    /// is not an edit of the live row, so it goes to the insert path, where a user tombstone of its own
    /// record blocks it (<see cref="SoftDeleteDedupExtensions.GetBlockingLegacyIdsAsync{TEntity}(NocturneDbContext, IEnumerable{TEntity}, CancellationToken)"/>).
    /// A write that names the stored record (<see cref="NamedRecordScope"/>) is its edit whatever client
    /// ids it carries.
    /// </remarks>
    internal static bool IsStoredRecord(V4TimeSeriesEntityBase stored, Func<V4TimeSeriesEntityBase> incoming) =>
        stored.LegacyId is not { } legacyId
        || !TreatmentClientId.IsSynthetic(legacyId)
        || NamedRecordScope.Names(legacyId)
        || !TreatmentClientId.IsDifferentRecord(
            legacyId,
            TreatmentClientId.AllOf(incoming().AdditionalPropertiesJson),
            TreatmentClientId.AllOf(stored.AdditionalPropertiesJson));

    /// <summary>As <see cref="DecomposedTreatmentTable.CopiesTakenWithAsync"/>, for a delete of the treatment spans <paramref name="matched"/>.</summary>
    public static Task<IReadOnlyList<LinkedCopy>> SpanCopiesTakenWithAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> matched, IReadOnlyCollection<Guid> kept, CancellationToken ct) =>
        db.CopiesTakenWithAsync(matched, SourcedLegacyRows.Spans, kept, ct);

    /// <summary>The table whose rows <paramref name="record"/> is stored as.</summary>
    internal static DecomposedTreatmentTable Of(IV4Record record) =>
        All.FirstOrDefault(t => t.Model.IsInstanceOfType(record))
        ?? throw new ArgumentException($"{record.GetType().Name} is not a decomposed treatment record", nameof(record));

    /// <summary>
    /// The activations a window delete takes: those decomposed from a treatment, which every window
    /// read serves. A connector's are not treatments.
    /// </summary>
    private static IQueryable<ProfileActivationEntity> ServedInWindow(
        IQueryable<ProfileActivationEntity> rows, DateTime? from, DateTime? to) =>
        rows.InWindow(from, to).Where(a => a.LegacyId != null);
}

/// <summary>A legacy id one of <see cref="DecomposedTreatmentTables"/> stores, and its row's event time.</summary>
public sealed record StoredLegacyId(string LegacyId, DateTime At);

/// <summary>
/// A copy a delete takes with the row it matches (<see cref="DecomposedTreatmentTable.CopiesTakenWithAsync"/>), with
/// the duplicate group it is in and its event time.
/// </summary>
public sealed record LinkedCopy(Guid Group, Guid Id, string? LegacyId, DateTime At);

/// <summary>One of <see cref="DecomposedTreatmentTables"/>.</summary>
public abstract class DecomposedTreatmentTable(Type model)
{
    /// <summary>The model type the table's rows are served as, which a write to it reports.</summary>
    public Type Model { get; } = model;

    /// <param name="db">The context whose rows are deleted.</param>
    /// <param name="legacyIds">The legacy ids whose rows are deleted.</param>
    /// <param name="source">Only this data source's rows, or every source's when null.</param>
    /// <param name="audit">The audit context the delete is attributed through.</param>
    /// <param name="scope">The scope the delete is recorded under.</param>
    /// <param name="duplicates">
    /// How duplicate copies of the deleted rows are handled. <see cref="DuplicateDelete.EveryCopy"/> is a
    /// person's delete, which a table with its own rule for one defers to (device events:
    /// <see cref="DeviceEventRepository.PersonsDeletesOfAsync"/>).
    /// </param>
    /// <param name="kept">The ids of rows the delete leaves (<see cref="AuditedBulkDeleteExtensions.SparingAsync{T}"/>).</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <remarks>
    /// A legacy id fans out to a handful of correlated rows, so even a batch's ids reach few. The
    /// per-record audit rows <see cref="AuditedBulkDeleteExtensions.AuditedSoftDeleteWithEntitiesAsync{T}"/>
    /// writes below its cap are the right shape for that.
    /// </remarks>
    public abstract Task<AuditedSoftDeleteResult<Guid>> SoftDeleteAsync(
        NocturneDbContext db, string[] legacyIds, string? source, IAuditContext audit, string scope,
        DuplicateDelete duplicates, IReadOnlyCollection<Guid> kept, CancellationToken ct);

    /// <summary>Soft-deletes the live rows among <paramref name="ids"/>, and nothing else stored under their legacy ids.</summary>
    public abstract Task<AuditedSoftDeleteResult<Guid>> SoftDeleteRowsAsync(
        NocturneDbContext db, Guid[] ids, IAuditContext audit, string scope, DuplicateDelete duplicates, CancellationToken ct);

    /// <summary>
    /// The copies a soft delete of the rows under <paramref name="legacyIds"/>, and of <paramref name="rowIds"/>, takes
    /// with them when it takes every copy and leaves <paramref name="kept"/>.
    /// </summary>
    public abstract Task<IReadOnlyList<LinkedCopy>> CopiesTakenWithAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] rowIds, IReadOnlyCollection<Guid> kept, CancellationToken ct);

    /// <summary>The records of the rows among <paramref name="ids"/>, deleted ones included, that the clamp the context reads under shows.</summary>
    public abstract Task<IReadOnlyList<IV4Record>> RecordsAsync(NocturneDbContext db, Guid[] ids, CancellationToken ct);

    /// <summary>The live rows under <paramref name="legacyIds"/>, as the clamp the context reads under shows them.</summary>
    internal abstract Task<List<StoredGroupRow>> LiveUnderAsync(NocturneDbContext db, string[] legacyIds, CancellationToken ct);

    /// <summary>The live rows at one of <paramref name="times"/>, in the order they were created.</summary>
    internal abstract Task<IReadOnlyList<IV4Record>> StoredAtAsync(NocturneDbContext db, DateTime[] times, CancellationToken ct);

    public abstract Task<AuditedSoftDeleteResult<Guid>> SoftDeleteInWindowAsync(
        NocturneDbContext db, DateTime? from, DateTime? to, IAuditContext audit, string scope, CancellationToken ct);

    /// <summary>The ids of the rows a window delete of this table takes.</summary>
    public abstract Task<List<Guid>> IdsInWindowAsync(NocturneDbContext db, DateTime? from, DateTime? to, CancellationToken ct);

    /// <summary>
    /// This source's live rows whose event it has in the window, each with that time. A time a person set
    /// (<see cref="PersonEdits"/>) says nothing about the source's, so such a row goes by the time its first edit
    /// replaced, and is left out when the audit log no longer holds that.
    /// </summary>
    public abstract Task<List<StoredLegacyId>> StoredFromSourceAsync(
        NocturneDbContext db, string source, DateTime from, DateTime to, CancellationToken ct);

    /// <summary>This source's live rows under <paramref name="legacyIds"/>, whatever their time.</summary>
    public abstract Task<List<StoredLegacyId>> StoredFromSourceAsync(
        NocturneDbContext db, string source, string[] legacyIds, CancellationToken ct);

    /// <summary>The ids of <paramref name="legacyIds"/> that block re-creation, and whether a live row holds each.</summary>
    internal abstract Task<IEnumerable<(string Key, bool Live)>> BlockingAsync(
        NocturneDbContext db, HashSet<string> legacyIds, CancellationToken ct);

    /// <summary><see cref="IDecomposedTreatmentKeys.GetFreedSyncIdentifiersAsync"/> for this table.</summary>
    internal abstract Task<IReadOnlyList<(string SyncIdentifier, string LegacyId)>> FreedSyncIdentifiersAsync(
        NocturneDbContext db, string source, string[] syncIdentifiers, CancellationToken ct);

    /// <summary>Stages <paramref name="record"/> as a row already soft-deleted at <paramref name="deletedAt"/>.</summary>
    internal abstract void AddDeleted(NocturneDbContext db, IV4Record record, DateTime deletedAt);

    /// <summary>
    /// The rows <see cref="BlockingAsync"/> finds under <paramref name="legacyIds"/>, each with the client
    /// ids it keeps; a block an erased row left holds <see cref="SoftDeleteDedupExtensions.ErasedRecordClientIds"/>.
    /// </summary>
    internal abstract Task<List<HeldClientIds>> HeldClientIdsAsync(
        NocturneDbContext db, HashSet<string> legacyIds, CancellationToken ct);

    /// <summary>The rows stored under <paramref name="legacyIdForms"/>, deleted ones included.</summary>
    internal abstract IQueryable<TreatmentRowLife> Lives(NocturneDbContext db, string[] legacyIdForms);

    /// <summary>The ids of <paramref name="legacyIds"/> a soft-deleted row is stored under, whoever deleted it.</summary>
    internal abstract Task<List<string>> DeletedAsync(
        NocturneDbContext db, HashSet<string> legacyIds, CancellationToken ct);

    internal abstract Task<List<(string LegacyId, string? Fingerprint)>> FingerprintsFromSourceAsync(
        NocturneDbContext db, string source, string[] legacyIds, CancellationToken ct);

    /// <summary>
    /// Stamps this source's rows under <paramref name="legacyIds"/> that carry no fingerprint yet, each
    /// with the fingerprint at its id's index in <paramref name="fingerprints"/>, in one statement.
    /// </summary>
    internal abstract Task StampUnfingerprintedAsync(
        NocturneDbContext db, string source, string[] legacyIds, string[] fingerprints, CancellationToken ct);

    /// <summary>The correlation id of each row of this table among <paramref name="ids"/> that has one.</summary>
    internal abstract Task<List<(Guid Id, Guid CorrelationId)>> CorrelationsAsync(NocturneDbContext db, Guid[] ids, CancellationToken ct);

    /// <summary>
    /// Stamps the live rows of a record of <paramref name="stamp"/>, matched by their own id, their legacy id
    /// or, unkeyed, <paramref name="byCorrelation"/>, in that order.
    /// </summary>
    internal abstract Task StampSentAsync(
        NocturneDbContext db,
        WriteBackSentStamp stamp,
        IReadOnlyDictionary<Guid, WriteBackSentRecord> byCorrelation,
        CancellationToken ct);

    /// <summary><see cref="WriteBackSentStamp.WriteDeletedAsync"/> for this table.</summary>
    internal abstract Task StampDeletedAsync(
        NocturneDbContext db, WriteBackSentStamp stamp, IReadOnlyDictionary<Guid, WriteBackSentRecord> records, CancellationToken ct);

    /// <summary><see cref="WriteBackSentStamp.WriteTakenBackAsync"/> for this table.</summary>
    internal abstract Task StampTakenBackAsync(NocturneDbContext db, WriteBackSentStamp stamp, string[] keys, CancellationToken ct);

    /// <summary><see cref="WriteBackSentStamp.RemovalAsync"/> for this table's rows under <paramref name="legacyIds"/> or among <paramref name="rowIds"/>.</summary>
    internal abstract Task<Func<CancellationToken, Task>> RemovalAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] rowIds, TimeProvider time, CancellationToken ct);

    /// <summary>Whether one of <paramref name="rowIds"/> is a live row of this table.</summary>
    internal abstract Task<bool> AnyLiveAsync(NocturneDbContext db, Guid[] rowIds, CancellationToken ct);

    /// <summary>
    /// The live, or deleted, rows of this table among <paramref name="rowIds"/> that hold a send upstream accepted, only
    /// those a person or a credential deleted, or only the others, when <paramref name="byPerson"/> says.
    /// </summary>
    internal abstract Task<List<KeptSend>> KeptSendsAsync(
        NocturneDbContext db, Guid[] rowIds, bool deleted, bool? byPerson, CancellationToken ct);

    /// <summary>The live rows of this table under <paramref name="legacyIds"/> that hold a send upstream accepted.</summary>
    internal abstract Task<List<KeptSend>> KeptSendsUnderAsync(NocturneDbContext db, string[] legacyIds, CancellationToken ct);

    /// <summary>
    /// The live, or deleted, rows of this table under <paramref name="legacyIds"/> or among <paramref name="rowIds"/>, each
    /// with its legacy id.
    /// </summary>
    internal abstract Task<List<KeyValuePair<Guid, string?>>> IdsUnderAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] rowIds, bool deleted, CancellationToken ct);

    /// <summary>
    /// The group of each row, deleted ones included, that has one of the legacy ids or row ids, null for one in none, and
    /// what it keeps of its sends.
    /// </summary>
    internal abstract Task<List<(Guid? Group, string? Sends)>> EverUnderAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] rowIds, CancellationToken ct);

    /// <summary>This source's live rows and user tombstones under <paramref name="legacyIds"/>.</summary>
    internal abstract Task<List<(StoredLegacyId Row, bool Live)>> ClientIdRowsAsync(
        NocturneDbContext db, string source, string[] legacyIds, CancellationToken ct);

    /// <summary>Moves this source's live rows and user tombstones from one legacy id to another.</summary>
    internal abstract Task<int> RekeyAsync(NocturneDbContext db, string source, string from, string to, CancellationToken ct);

    /// <summary>The ids of <paramref name="legacyIds"/>, in any case, that a live row not among <paramref name="except"/> holds.</summary>
    internal abstract Task<List<string>> LiveLegacyIdsBesideAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] except, CancellationToken ct);

    /// <summary>Stages <see cref="IDecomposedTreatmentKeys.HandOverAsync"/> for this table's rows, and answers those it moves.</summary>
    internal abstract Task<IReadOnlyList<Guid>> StageHandoverAsync(
        NocturneDbContext db, IReadOnlyCollection<LegacyIdHandover> handovers, CancellationToken ct);

    /// <summary>Stages <see cref="IDecomposedTreatmentKeys.GatherCopiesAsync"/> for this table's rows, and answers the copies that took their key.</summary>
    internal abstract Task<IReadOnlyList<SecondCopy>> StageGatherAsync(
        NocturneDbContext db, IReadOnlyCollection<SecondCopy> copies, CancellationToken ct);

    /// <summary><see cref="StoredCopies.StageMergeAsync{T}"/> for this table's rows.</summary>
    internal abstract Task<IReadOnlyList<(Guid Kept, Guid Copy)>> StageMergeAsync(
        NocturneDbContext db, IReadOnlyCollection<SecondCopy> copies, KeptCorrections corrections, bool written, CancellationToken ct);

    /// <summary>Stages a copy of this source's user tombstones under <paramref name="legacyId"/> for each of <paramref name="copyTo"/>.</summary>
    internal abstract Task AddTombstoneCopiesAsync(
        NocturneDbContext db, string source, string legacyId, string[] copyTo, CancellationToken ct);
}

/// <inheritdoc cref="DecomposedTreatmentTable"/>
internal sealed class DecomposedTreatmentTable<T>(
    Type model,
    Func<NocturneDbContext, DbSet<T>> rowsOf,
    Func<IQueryable<T>, DateTime?, DateTime?, IQueryable<T>> inWindow,
    Func<IV4Record, T> toEntity,
    Func<T, IV4Record> toModel,
    Func<NocturneDbContext, IQueryable<T>, CancellationToken, Task<IReadOnlyList<(IQueryable<T> Rows, DuplicateDelete Duplicates)>>>? personsDelete) : DecomposedTreatmentTable(model)
    where T : class, IV4TimeSeriesEntity, IAuditable, IUpstreamFingerprinted, IWriteBackSent, ISystemTimestamped, IWireHashedKey, IWriterStamped
{
    private static readonly bool IsSyncKeyed = typeof(ISyncDedupable).IsAssignableFrom(typeof(T));
    private static readonly bool KeepsEdits = typeof(IPersonEditedEntity).IsAssignableFrom(typeof(T));

    public override async Task<AuditedSoftDeleteResult<Guid>> SoftDeleteAsync(
        NocturneDbContext db, string[] legacyIds, string? source, IAuditContext audit, string scope,
        DuplicateDelete duplicates, IReadOnlyCollection<Guid> kept, CancellationToken ct)
    {
        var matched = Under(db, legacyIds).Where(e => source == null || e.DataSource == source);
        List<AuditedSoftDeleteResult<Guid>> deletes = [];
        foreach (var (sparing, asked) in await db.SparingAsync(matched, kept, duplicates, ct))
            foreach (var (rows, copies) in await DeletesOfAsync(db, sparing, asked, ct))
                deletes.Add(await db.AuditedSoftDeleteWithIdsAsync(rows, audit, scope, copies, ct: ct));
        return deletes is [var only]
            ? only
            : new AuditedSoftDeleteResult<Guid>(
                deletes.Sum(d => d.Count), [.. deletes.SelectMany(d => d.Entities)], [.. deletes.SelectMany(d => d.Promoted)],
                [.. deletes.SelectMany(d => d.Reidentified)], [.. deletes.SelectMany(d => d.StreamPromoted)])
            {
                Copies = [.. deletes.SelectMany(d => d.Copies)],
            };
    }

    public override Task<AuditedSoftDeleteResult<Guid>> SoftDeleteRowsAsync(
        NocturneDbContext db, Guid[] ids, IAuditContext audit, string scope, DuplicateDelete duplicates, CancellationToken ct) =>
        db.AuditedSoftDeleteWithIdsAsync(rowsOf(db).Where(e => ids.Contains(e.Id)), audit, scope, duplicates, ct: ct);

    public override async Task<IReadOnlyList<IV4Record>> RecordsAsync(NocturneDbContext db, Guid[] ids, CancellationToken ct) =>
        [.. (await db.LookUpPlannedForAsync(
            ids.Length, token => rowsOf(db).IncludingDeleted().AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(token), ct))
            .Select(toModel)];

    private async Task<IReadOnlyList<(IQueryable<T> Rows, DuplicateDelete Duplicates)>> DeletesOfAsync(
        NocturneDbContext db, IQueryable<T> rows, DuplicateDelete duplicates, CancellationToken ct)
        => duplicates == DuplicateDelete.EveryCopy && personsDelete is not null
            ? await personsDelete(db, rows, ct)
            : [(rows, duplicates)];

    public override Task<IReadOnlyList<LinkedCopy>> CopiesTakenWithAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] rowIds, IReadOnlyCollection<Guid> kept, CancellationToken ct)
    {
        var forms = LegacyIdCase.LookupForms(legacyIds);
        return db.CopiesTakenWithAsync(
            rowsOf(db).Where(e => (e.LegacyId != null && forms.Contains(e.LegacyId)) || rowIds.Contains(e.Id)),
            SourcedLegacyRows.Legacy<T>(), kept, ct);
    }

    private IQueryable<T> Under(NocturneDbContext db, string[] legacyIds)
    {
        var forms = LegacyIdCase.LookupForms(legacyIds);
        return rowsOf(db).Where(e => e.LegacyId != null && forms.Contains(e.LegacyId));
    }

    internal override async Task<List<StoredGroupRow>> LiveUnderAsync(NocturneDbContext db, string[] legacyIds, CancellationToken ct)
    {
        var rows = Under(db, legacyIds).AsNoTracking();
        if (rows is IQueryable<BolusCalculationEntity> calculations)
            return await CalculationsAsync(db, calculations, ct);

        var keyed = rows is IQueryable<TempBasalEntity> temps
            ? temps.Select(e => new { e.LegacyId, e.CorrelationId, e.DataSource, e.SyncIdentifier, IsExtendedBolus = e.ExtendedBolusRate != null })
            : IsSyncKeyed
            ? rows.Select(e => new { e.LegacyId, e.CorrelationId, e.DataSource, SyncIdentifier = EF.Property<string?>(e, nameof(ISyncDedupable.SyncIdentifier)), IsExtendedBolus = false })
            : rows.Select(e => new { e.LegacyId, e.CorrelationId, e.DataSource, SyncIdentifier = (string?)null, IsExtendedBolus = false });
        return [.. (await keyed.ToListAsync(ct))
            .Select(e => new StoredGroupRow(Model, e.LegacyId!, e.CorrelationId, e.DataSource, e.SyncIdentifier, e.IsExtendedBolus))];
    }

    private async Task<List<StoredGroupRow>> CalculationsAsync(
        NocturneDbContext db, IQueryable<BolusCalculationEntity> rows, CancellationToken ct)
    {
        var calculations = (await rows.ToListAsync(ct)).ConvertAll(BolusCalculationMapper.ToDomainModel);
        if (calculations.Count == 0)
            return [];

        Guid?[] ids = [.. calculations.Select(c => (Guid?)c.Id)];
        var boluses = (await db.Boluses.AsNoTracking().Where(b => ids.Contains(b.BolusCalculationId)).ToListAsync(ct))
            .ConvertAll(BolusMapper.ToDomainModel);
        return calculations.ConvertAll(c => new StoredGroupRow(
            Model, c.LegacyId!, c.CorrelationId, c.DataSource, SyncIdentifier: null,
            IsUploadedCalculation: TreatmentUploadedEventType.For(
                c, boluses.Find(b => b.BolusCalculationId == c.Id && b.LegacyId == c.LegacyId)) is not null));
    }

    internal override async Task<IReadOnlyList<IV4Record>> StoredAtAsync(NocturneDbContext db, DateTime[] times, CancellationToken ct) =>
        [.. (await rowsOf(db).AsNoTracking().AtInstants(times).OrderBy(e => e.Id).ToListAsync(ct)).Select(toModel)];

    public override Task<AuditedSoftDeleteResult<Guid>> SoftDeleteInWindowAsync(
        NocturneDbContext db, DateTime? from, DateTime? to, IAuditContext audit, string scope, CancellationToken ct)
        => db.AuditedSoftDeleteNamingRowsAsync(inWindow(rowsOf(db), from, to), audit, scope, ct: ct);

    public override Task<List<Guid>> IdsInWindowAsync(NocturneDbContext db, DateTime? from, DateTime? to, CancellationToken ct)
        => inWindow(rowsOf(db), from, to).AsNoTracking().Select(e => e.Id).ToListAsync(ct);

    public override async Task<List<StoredLegacyId>> StoredFromSourceAsync(
        NocturneDbContext db, string source, DateTime from, DateTime to, CancellationToken ct)
    {
        var rows = rowsOf(db).AsNoTracking();
        if (!KeepsEdits)
            return await inWindow(rows, from, to).StoredFromSource(source).ToListAsync(ct);

        // The source had the record before a person edited it, so an edit made before the window started is of a
        // record from before it.
        var type = MutationAuditInterceptor.EntityName(typeof(T));
        var edits = db.MutationAuditLog.AsNoTracking().Where(a => a.EntityType == type && a.Action == "update");
        var moved = rows.Where(e => e.DataSource == source && e.LegacyId != null).Where(PersonEdits.IsMoved<T>(true));
        var held = (await inWindow(moved, from, to).ToListAsync(ct))
            .Concat(await moved
                .Where(e => edits.Where(a => a.CreatedAt >= from).Select(a => a.EntityId).Contains(e.Id))
                .ToListAsync(ct))
            .DistinctBy(e => e.Id)
            .ToDictionary(e => e.Id);
        if (held.Count == 0)
            return await inWindow(rows, from, to).StoredFromSource(source).ToListAsync(ct);

        Guid[] ids = [.. held.Keys];
        var stored = await inWindow(rows, from, to).Where(e => !ids.Contains(e.Id)).StoredFromSource(source).ToListAsync(ct);
        var replaced = await edits
            .Where(a => a.EntityId != null && ids.Contains(a.EntityId.Value) && a.ChangesJson != null)
            .OrderBy(a => a.CreatedAt)
            .Select(a => new { Id = a.EntityId!.Value, a.ChangesJson })
            .ToListAsync(ct);
        stored.AddRange(replaced
            .Select(a => (a.Id, At: PersonEdits.TimeReplacedBy(a.ChangesJson!)))
            .Where(a => a.At is not null)
            .DistinctBy(a => a.Id)
            .Where(a => a.At >= from && a.At <= to)
            .Select(a => new StoredLegacyId(held[a.Id].LegacyId!, a.At!.Value)));
        return stored;
    }

    public override Task<List<StoredLegacyId>> StoredFromSourceAsync(
        NocturneDbContext db, string source, string[] legacyIds, CancellationToken ct)
        => rowsOf(db).AsNoTracking().FromSource(source, legacyIds).StoredAt().ToListAsync(ct);

    internal override async Task<IEnumerable<(string Key, bool Live)>> BlockingAsync(
        NocturneDbContext db, HashSet<string> legacyIds, CancellationToken ct)
        => (await db.GetBlockingLegacyIdsAsync<T>(legacyIds, ct)).Rows();

    internal override async Task<List<HeldClientIds>> HeldClientIdsAsync(
        NocturneDbContext db, HashSet<string> legacyIds, CancellationToken ct)
        => [.. (await db.GetBlockingClientIdsAsync<T>(legacyIds, ct)).Select(row => new HeldClientIds(row.Key, row.Live, row.ClientIds))];

    internal override async Task<IReadOnlyList<(string SyncIdentifier, string LegacyId)>> FreedSyncIdentifiersAsync(
        NocturneDbContext db, string source, string[] syncIdentifiers, CancellationToken ct)
    {
        if (!IsSyncKeyed)
            return [];

        var rows = await rowsOf(db).IncludingDeleted().AsNoTracking()
            .Where(e => e.DataSource == source
                && syncIdentifiers.Contains(EF.Property<string>(e, nameof(ISyncDedupable.SyncIdentifier))))
            .Select(e => new
            {
                SyncIdentifier = EF.Property<string>(e, nameof(ISyncDedupable.SyncIdentifier)),
                e.LegacyId,
                e.DeletedAt,
                Holds = e.DeletedAt == null || EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty),
            })
            .ToListAsync(ct);
        var erased = rows.Count == 0
            ? new HashSet<string>()
            : await db.HeldKeysAsync<T>(
                RecreationBlockKind.SyncKey, syncIdentifiers.Select(id => SoftDeleteDedupExtensions.SyncKey(source, id)!), ct);
        return
        [
            .. rows.GroupBy(r => r.SyncIdentifier, StringComparer.Ordinal)
                .Where(g => !g.Any(r => r.Holds) && !erased.Contains(SoftDeleteDedupExtensions.SyncKey(source, g.Key)!))
                .Select(g => (g.Key, g.MaxBy(r => r.DeletedAt)!.LegacyId))
                .Where(r => r.LegacyId is { Length: > 0 })
                .Select(r => (r.Key, r.LegacyId!)),
        ];
    }

    internal override void AddDeleted(NocturneDbContext db, IV4Record record, DateTime deletedAt)
    {
        var row = toEntity(record);
        row.DeletedAt = deletedAt;
        rowsOf(db).Add(row);
    }

    internal override IQueryable<TreatmentRowLife> Lives(NocturneDbContext db, string[] legacyIdForms) =>
        rowsOf(db).IncludingDeleted()
            .Where(e => e.LegacyId != null && legacyIdForms.Contains(e.LegacyId))
            .Select(e => new TreatmentRowLife
            {
                LegacyId = e.LegacyId!,
                DeletedAt = e.DeletedAt,
                ByUser = EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty),
            });

    internal override async Task<List<string>> DeletedAsync(
        NocturneDbContext db, HashSet<string> legacyIds, CancellationToken ct)
    {
        var forms = LegacyIdCase.LookupForms(legacyIds);
        var deleted = await rowsOf(db).IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt != null && e.LegacyId != null && forms.Contains(e.LegacyId))
            .Select(e => e.LegacyId!)
            .Distinct()
            .ToListAsync(ct);
        deleted.AddRange(await db.HeldKeysAsync<T>(RecreationBlockKind.LegacyId, legacyIds, ct));
        return deleted;
    }

    internal override Task<List<(string LegacyId, string? Fingerprint)>> FingerprintsFromSourceAsync(
        NocturneDbContext db, string source, string[] legacyIds, CancellationToken ct)
        => rowsOf(db).FingerprintsFromSourceAsync(source, legacyIds, ct);

    internal override Task StampUnfingerprintedAsync(
        NocturneDbContext db, string source, string[] legacyIds, string[] fingerprints, CancellationToken ct)
        => rowsOf(db).StampUnfingerprintedAsync(source, legacyIds, fingerprints, ct);

    internal override async Task<List<(Guid Id, Guid CorrelationId)>> CorrelationsAsync(
        NocturneDbContext db, Guid[] ids, CancellationToken ct)
        => (await rowsOf(db).AsNoTracking()
                .Where(e => ids.Contains(e.Id) && e.CorrelationId != null && e.CorrelationId != Guid.Empty)
                .Select(e => new { e.Id, CorrelationId = e.CorrelationId!.Value })
                .ToListAsync(ct))
            .Select(e => (e.Id, e.CorrelationId))
            .ToList();

    internal override async Task StampSentAsync(
        NocturneDbContext db,
        WriteBackSentStamp stamp,
        IReadOnlyDictionary<Guid, WriteBackSentRecord> byCorrelation,
        CancellationToken ct)
    {
        var ids = LegacyIdCase.LookupForms(stamp.ByLegacyId.Keys);
        Guid[] rowIds = [.. stamp.ByRow.Keys];
        Guid[] groups = [.. byCorrelation.Keys];
        var rows = await rowsOf(db).AsNoTracking()
            .Where(e => (e.LegacyId != null && ids.Contains(e.LegacyId))
                || rowIds.Contains(e.Id)
                || (e.LegacyId == null && e.CorrelationId != null && groups.Contains(e.CorrelationId.Value)))
            .Select(e => new { e.Id, e.LegacyId, e.CorrelationId, e.WriteBackSentFingerprint })
            .ToListAsync(ct);

        var sent = new List<SentRow>(rows.Count);
        foreach (var row in rows)
        {
            var record = stamp.ByRow.GetValueOrDefault(row.Id) ?? stamp.NamedBy(row.LegacyId)
                ?? (row.LegacyId is null && row.CorrelationId is { } group ? byCorrelation.GetValueOrDefault(group) : null);
            if (record is not null)
                sent.Add(SentRow.Of(row.Id, row.LegacyId, record, row.WriteBackSentFingerprint));
        }

        await stamp.WriteAsync(rowsOf(db).IncludingDeleted(), sent, ct);
    }

    internal override Task StampDeletedAsync(
        NocturneDbContext db, WriteBackSentStamp stamp, IReadOnlyDictionary<Guid, WriteBackSentRecord> records, CancellationToken ct)
        => stamp.WriteDeletedAsync(rowsOf(db), records, ct);

    internal override Task StampTakenBackAsync(NocturneDbContext db, WriteBackSentStamp stamp, string[] keys, CancellationToken ct)
        => stamp.WriteTakenBackAsync(rowsOf(db), keys, ct);

    internal override Task<Func<CancellationToken, Task>> RemovalAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] rowIds, TimeProvider time, CancellationToken ct)
        => WriteBackSentStamp.RemovalAsync(
            rowsOf(db).Where(e => (e.LegacyId != null && legacyIds.Contains(e.LegacyId)) || rowIds.Contains(e.Id)), time, ct);

    internal override Task<bool> AnyLiveAsync(NocturneDbContext db, Guid[] rowIds, CancellationToken ct)
        => rowsOf(db).AnyAsync(e => rowIds.Contains(e.Id) && e.DeletedAt == null, ct);

    internal override Task<List<KeptSend>> KeptSendsAsync(
        NocturneDbContext db, Guid[] rowIds, bool deleted, bool? byPerson, CancellationToken ct)
        => rowsOf(db).IncludingDeleted()
            .Where(e => rowIds.Contains(e.Id) && (e.DeletedAt != null) == deleted
                && (byPerson == null || EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty) == byPerson))
            .KeptSendsAsync(e => new KeptSend(e.Id, e.LegacyId, e.DataSource, e.WriteBackSentFingerprint!), ct);

    internal override Task<List<KeptSend>> KeptSendsUnderAsync(NocturneDbContext db, string[] legacyIds, CancellationToken ct)
        => rowsOf(db).Where(e => e.LegacyId != null && legacyIds.Contains(e.LegacyId) && e.DeletedAt == null)
            .KeptSendsAsync(e => new KeptSend(e.Id, e.LegacyId, e.DataSource, e.WriteBackSentFingerprint!), ct);

    internal override Task<List<KeyValuePair<Guid, string?>>> IdsUnderAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] rowIds, bool deleted, CancellationToken ct)
    {
        // A partial index holds the legacy ids of the live rows and another those of the deleted ones.
        var rows = rowsOf(db).IncludingDeleted().AsNoTracking();
        rows = deleted ? rows.Where(e => e.DeletedAt != null) : rows.Where(e => e.DeletedAt == null);
        return db.LookUpPlannedForAsync(
            legacyIds.Length,
            token => rows.Where(e => (e.LegacyId != null && legacyIds.Contains(e.LegacyId)) || rowIds.Contains(e.Id))
                .Select(e => new KeyValuePair<Guid, string?>(e.Id, e.LegacyId)).ToListAsync(token),
            ct);
    }

    internal override async Task<List<(Guid? Group, string? Sends)>> EverUnderAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] rowIds, CancellationToken ct)
    {
        var ever = new List<(Guid? Group, string? Sends)>();
        // A partial index holds the legacy ids of the live rows and another those of the deleted ones.
        foreach (var deleted in new[] { false, true })
        {
            var rows = rowsOf(db).IncludingDeleted().AsNoTracking();
            rows = deleted ? rows.Where(e => e.DeletedAt != null) : rows.Where(e => e.DeletedAt == null);
            var found = await db.LookUpPlannedForAsync(
                legacyIds.Length,
                token => rows.Where(e => (e.LegacyId != null && legacyIds.Contains(e.LegacyId)) || rowIds.Contains(e.Id))
                    .Select(e => new { e.CorrelationId, e.WriteBackSentFingerprint }).ToListAsync(token),
                ct);
            ever.AddRange(found.Select(e => (e.CorrelationId == Guid.Empty ? null : e.CorrelationId, e.WriteBackSentFingerprint)));
        }

        return ever;
    }

    internal override async Task<List<(StoredLegacyId Row, bool Live)>> ClientIdRowsAsync(
        NocturneDbContext db, string source, string[] legacyIds, CancellationToken ct)
    {
        var stored = BlockingRows(db).AsNoTracking().FromSource(source, legacyIds);
        var live = await stored.Where(e => e.DeletedAt == null).StoredAt().ToListAsync(ct);
        var deleted = await stored.Where(e => e.DeletedAt != null).StoredAt().ToListAsync(ct);
        return
        [
            .. live.Select(r => (r, Live: true)),
            .. deleted.Select(r => (r, Live: false)),
        ];
    }

    internal override Task<int> RekeyAsync(NocturneDbContext db, string source, string from, string to, CancellationToken ct)
        => BlockingRows(db).FromSource(source, [from]).RekeyAsync(LegacyIdCase.Stored(to)!, ct);

    internal override Task<List<string>> LiveLegacyIdsBesideAsync(
        NocturneDbContext db, string[] legacyIds, Guid[] except, CancellationToken ct)
        => Under(db, legacyIds).AsNoTracking().Where(e => !except.Contains(e.Id)).Select(e => e.LegacyId!).ToListAsync(ct);

    internal override async Task<IReadOnlyList<Guid>> StageHandoverAsync(
        NocturneDbContext db, IReadOnlyCollection<LegacyIdHandover> handovers, CancellationToken ct)
    {
        var held = (await db.GetBlockingLegacyIdsAsync<T>([.. handovers.Select(h => LegacyIdCase.Stored(h.To)!)], ct)).Held
            .Select(LegacyIdCase.Stored)
            .ToHashSet();
        Guid[] ids = [.. handovers.Select(h => h.RowId)];
        var rows = await rowsOf(db).Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        var moved = new List<Guid>();
        foreach (var handover in handovers)
        {
            var to = LegacyIdCase.Stored(handover.To)!;
            if (!rows.TryGetValue(handover.RowId, out var row)
                || LegacyIdCase.Stored(row.LegacyId) != LegacyIdCase.Stored(handover.From)
                || !held.Add(to))
                continue;

            row.LegacyId = to;
            row.WriteBackSentFingerprint = null;
            row.WrittenLive = false;
            moved.Add(row.Id);
        }

        return moved;
    }

    internal override Task<IReadOnlyList<SecondCopy>> StageGatherAsync(
        NocturneDbContext db, IReadOnlyCollection<SecondCopy> copies, CancellationToken ct) =>
        StoredCopies.StageGatherAsync(db, rowsOf(db), copies, ct);

    internal override Task<IReadOnlyList<(Guid Kept, Guid Copy)>> StageMergeAsync(
        NocturneDbContext db, IReadOnlyCollection<SecondCopy> copies, KeptCorrections corrections, bool written, CancellationToken ct) =>
        StoredCopies.StageMergeAsync(db, rowsOf(db), copies, corrections, written, ct);

    internal override async Task AddTombstoneCopiesAsync(
        NocturneDbContext db, string source, string legacyId, string[] copyTo, CancellationToken ct)
    {
        if (copyTo.Length == 0)
            return;

        var tombstones = await BlockingRows(db).AsNoTracking().FromSource(source, [legacyId])
            .Where(e => e.DeletedAt != null).ToListAsync(ct);
        DecomposedTreatmentKeys.AddTombstoneCopies(db, tombstones, copyTo, (e, id) => e.LegacyId = id);
    }

    private IQueryable<T> BlockingRows(NocturneDbContext db) =>
        rowsOf(db).IncludingDeleted().WhereBlocksRecreation();
}

/// <summary>A row a treatment was stored as, when it was deleted, null for a live one, and whether a person did.</summary>
internal sealed class TreatmentRowLife
{
    public required string LegacyId { get; init; }

    public DateTime? DeletedAt { get; init; }

    public bool ByUser { get; init; }
}
