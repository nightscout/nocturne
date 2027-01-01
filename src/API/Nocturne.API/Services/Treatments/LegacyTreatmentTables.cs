using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using Nocturne.API.Helpers;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// The V4 repositories the tables of <see cref="LegacyTreatmentTables"/> read and write through, and who reads: a share is
/// served less of a record than it holds (<see cref="TempBasalToTreatmentMapper.WithholdScheduledRate"/>).
/// </summary>
internal sealed record LegacyTreatmentRepositories(
    IBolusRepository Boluses,
    ICarbIntakeRepository CarbIntakes,
    IBGCheckRepository BGChecks,
    INoteRepository Notes,
    IDeviceEventRepository DeviceEvents,
    ITempBasalRepository TempBasals,
    IBolusCalculationRepository BolusCalculations,
    IProfileActivationRepository ProfileActivations,
    ISitePlacementRepository SitePlacements,
    ICategoryReadContext Reader
);

/// <summary>
/// The time window, page size and direction of one time-range projection read, and whether it also
/// reads the rows stored deleted, each of which is fetched with <see cref="FetchedRecord.Deleted"/> set.
/// </summary>
internal readonly record struct LegacyTreatmentRange(
    DateTime? From,
    DateTime? To,
    int Limit,
    bool Descending,
    bool IncludeDeleted = false
)
{
    /// <summary>The range between two instants given in Unix milliseconds, either optional.</summary>
    internal static LegacyTreatmentRange FromMills(
        long? fromMills, long? toMills, int limit, bool descending, bool includeDeleted = false) =>
        new(fromMills?.ToUtcDateTime(), toMills?.ToUtcDateTime(), limit, descending, includeDeleted);
}

/// <summary>
/// One record fetched for projection, carrying the table that owns it, the row's primary key, the
/// creation and modification stamps of the row it came from, and whether that row is soft-deleted,
/// which only a modified-since read and a time-range read that includes deleted rows return.
/// <see cref="ServedAs"/> is the id another row is served under, when the record is served under that row's identity
/// (<see cref="ILegacyTreatmentTable.ServeAsync"/>).
/// </summary>
internal readonly record struct FetchedRecord(
    ILegacyTreatmentTable Table,
    object Record,
    Guid Id,
    DateTime Created,
    DateTime Modified,
    bool Deleted = false,
    string? ServedAs = null
);

/// <summary>
/// A live duplicate group a write linked or wrote a member of: the row reads show it as, its live members this
/// table serves, whether a copy the write inserted fills a field of the treatment served, and whether the group
/// has a live member the write did not insert, which this table may not serve.
/// </summary>
internal sealed record ShownCopies(FetchedRecord Shown, IReadOnlyList<FetchedRecord> Members, bool Filled, bool HasStored);

/// <summary>
/// What reads served before a delete took records: <paramref name="Shown"/> under the id it was served as, the
/// record they show in its place, if any, the deleted copies they hid, and whether <paramref name="Left"/> is the same
/// record, which such a copy filled.
/// </summary>
internal readonly record struct RowBeforeDelete(
    FetchedRecord Shown, FetchedRecord? Left, IReadOnlyList<FetchedRecord> Hidden, bool Unfilled = false);

/// <summary>
/// A duplicate group whose primary reads hide: the correlation it is served with, and its records they show, with the
/// time of each, through which the group is served.
/// </summary>
internal sealed record HiddenPrimary(Guid? CorrelationId, IReadOnlyList<(DateTime At, FetchedRecord Row)> Shown);

/// <summary>Food breakdown rows for the carb intakes of one projected page, keyed by carb intake.</summary>
internal sealed class CarbFoodIndex
{
    internal static readonly CarbFoodIndex Empty = new([]);

    private readonly Dictionary<Guid, List<TreatmentFood>> _byCarbIntakeId;

    internal CarbFoodIndex(IEnumerable<TreatmentFood> foods) =>
        _byCarbIntakeId = foods
            .GroupBy(f => f.CarbIntakeId)
            .ToDictionary(g => g.Key, g => g.ToList());

    internal List<TreatmentFood> For(Guid carbIntakeId) =>
        _byCarbIntakeId.GetValueOrDefault(carbIntakeId, []);
}

/// <summary>
/// The reads of the legacy treatment projection that name what they want, an instant or a treatment id, rather than
/// a page: of one table, or of the span tables together (<see cref="LegacyStateSpanLookup"/>).
/// </summary>
/// <seealso cref="LegacyTreatmentTables.Lookups"/>
internal interface ILegacyTreatmentLookup
{
    /// <summary>Record type name, reported when a per-type fetch fails.</summary>
    string RecordType { get; }

    /// <summary>
    /// The records <see cref="ILegacyTreatmentTable.InRangeAsync"/> reads that start exactly at one of
    /// <paramref name="instants"/>: at each instant, the first <paramref name="limit"/> in the order a
    /// newest-first <see cref="ILegacyTreatmentTable.InRangeAsync"/> reads them, as a read of that instant alone returns them.
    /// </summary>
    Task<IReadOnlyList<FetchedRecord>> AtAsync(
        NocturneDbContext context,
        IReadOnlyCollection<DateTime> instants,
        int limit,
        CancellationToken ct
    );

    /// <summary>The shape of the query <see cref="AtAsync"/> runs.</summary>
    IQueryable AtQuery(NocturneDbContext context, IReadOnlyCollection<DateTime> instants);

    /// <summary>
    /// The live records written under one of <paramref name="treatmentKeys"/>, the treatment ids
    /// <see cref="LegacyTreatmentTables.ServedKey"/> reads, non-primary copies left out as
    /// <see cref="ILegacyTreatmentTable.ModifiedSinceAsync"/> leaves them out.
    /// </summary>
    Task<IReadOnlyList<FetchedRecord>> LiveByTreatmentKeyAsync(
        NocturneDbContext context,
        IReadOnlyCollection<string> treatmentKeys,
        CancellationToken ct
    );
}

/// <summary>
/// One V4 record type behind the legacy treatment projection, in the terms both read surfaces need:
/// a time-range read, a modified-since read, and the legacy <see cref="Treatment"/> a standalone
/// record of that type projects into.
/// </summary>
/// <seealso cref="LegacyTreatmentTables"/>
internal interface ILegacyTreatmentTable : ILegacyTreatmentLookup
{
    /// <summary>The model type of the records this table reads, whose writes change the treatments it serves.</summary>
    Type Model { get; }

    /// <summary>The treatments this table serves that start inside the window, bounds inclusive.</summary>
    Task<long> CountAsync(
        LegacyTreatmentRepositories repositories, NocturneDbContext context, DateTime? from, DateTime? to,
        ILogger logger, CancellationToken ct);

    /// <summary>
    /// A page of records within the requested window: the newest <see cref="LegacyTreatmentRange.Limit"/>
    /// newest first, or the oldest oldest first when <see cref="LegacyTreatmentRange.Descending"/> is false.
    /// Live rows only, unless <see cref="LegacyTreatmentRange.IncludeDeleted"/>.
    /// </summary>
    Task<IReadOnlyList<FetchedRecord>> InRangeAsync(
        LegacyTreatmentRepositories repositories,
        NocturneDbContext context,
        LegacyTreatmentRange range,
        CancellationToken ct
    );

    /// <summary>Every live record that starts exactly at one of <paramref name="instants"/>, non-primary copies included.</summary>
    Task<IReadOnlyList<FetchedRecord>> UploadsAtAsync(
        NocturneDbContext context, IReadOnlyCollection<DateTime> instants, CancellationToken ct);

    /// <summary>
    /// A page of records changed at or after <paramref name="cursorMills"/>, oldest first, ending on
    /// a millisecond boundary, soft-deleted rows included.
    /// </summary>
    /// <remarks>
    /// The boundary rule is <see cref="HistoryPage"/>'s. A live copy deduplication marked
    /// non-primary is left out, as every other treatment read leaves it out, so a client syncing
    /// through history is sent one copy of a dose two sources reported. A deleted copy is always
    /// delivered, so its tombstone reaches the client whatever deduplication decided about it.
    /// <para>
    /// A demotion is not sent: the demoted row's stamp does not move, and a client that already
    /// holds it keeps it. That copy stands for the same dose as the group's primary, and a
    /// tombstone for it would delete the uploader's own record on that client (AAPS invalidates its
    /// local treatment when history serves its identifier with <c>isValid: false</c>), so the client
    /// would stop counting a dose that was delivered. A primary that moves because its row was
    /// deleted is sent: the delete tombstones the old primary and stamps the promoted copy
    /// (<c>DuplicateGroupPrimaries.RepointAwayFromAsync</c>).
    /// </para>
    /// <para>What a delete of a whole source took from a loop that recorded it is left out (<see cref="LoopRecords"/>).</para>
    /// </remarks>
    Task<IReadOnlyList<FetchedRecord>> ModifiedSinceAsync(
        NocturneDbContext context,
        long cursorMills,
        int limit,
        ILogger logger,
        CancellationToken ct
    );

    /// <summary>
    /// The live records carrying one of <paramref name="correlationIds"/>, non-primary copies left
    /// out as <see cref="ModifiedSinceAsync"/> leaves them out.
    /// </summary>
    Task<IReadOnlyList<FetchedRecord>> LiveByCorrelationAsync(
        NocturneDbContext context,
        IReadOnlyCollection<Guid> correlationIds,
        CancellationToken ct
    );

    /// <summary>
    /// The records <paramref name="recordIds"/> and every one linked with them as a copy, live or deleted, shown or not.
    /// </summary>
    Task<IReadOnlyList<FetchedRecord>> WithCopiesAsync(
        NocturneDbContext context,
        IReadOnlyCollection<Guid> recordIds,
        CancellationToken ct
    );

    /// <summary>Projects a record this table owns that is not part of a meal pairing.</summary>
    Treatment Project(object record, CarbFoodIndex foods);

    /// <summary>
    /// <paramref name="rows"/>, this table's, as v1 and v3 serve them
    /// (<see cref="DuplicateGroupServing.ServeAsync{TEntity, TModel}"/>): one result per row in their
    /// order, null where an earlier row serves the same duplicate group.
    /// </summary>
    Task<IReadOnlyList<FetchedRecord?>> ServeAsync(
        NocturneDbContext context, IReadOnlyList<FetchedRecord> rows, CancellationToken ct);

    /// <summary>
    /// The duplicate groups of <paramref name="rows"/>, which a write linked or wrote over, each once, given the
    /// rows it <paramref name="inserted"/>. A group reads do not show the writer is left out.
    /// </summary>
    Task<IReadOnlyList<ShownCopies>> CopiesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> rows, IReadOnlySet<Guid> inserted, CancellationToken ct);

    /// <summary>
    /// What this table served of the records of <paramref name="deleted"/> before a write deleted them, each duplicate
    /// group once, given those of them that were hidden <paramref name="copies"/>.
    /// </summary>
    Task<IReadOnlyList<RowBeforeDelete>> BeforeDeleteAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> deleted, IReadOnlySet<Guid> copies, CancellationToken ct);

    /// <summary>
    /// The live records among <paramref name="ids"/>, non-primary copies left out as <see cref="ModifiedSinceAsync"/>
    /// leaves them out.
    /// </summary>
    Task<IReadOnlyList<FetchedRecord>> LiveByIdAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>The treatment ids this table's live records were written under.</summary>
    IQueryable<string> TreatmentKeys(NocturneDbContext context);

    /// <summary>This table's <see cref="LegacyWireIdLookups.SystemDeleted{TEntity}"/>.</summary>
    IQueryable<LegacyWireIdLookups.KeyedRow> SystemDeleted(
        NocturneDbContext context, IReadOnlyCollection<(string Id, Guid Low, Guid High)> ranges);
}

/// <summary>
/// A <see cref="ILegacyTreatmentTable"/> whose stored records a client-sent treatment id names by
/// <see cref="LegacyRecordKey"/>: every table but the state spans, which
/// <see cref="LegacyTreatmentStore"/> reaches in any form they are served in.
/// </summary>
/// <seealso cref="LegacyTreatmentTables.ByServedPrecedence"/>
internal interface ILegacyKeyedTreatmentTable : ILegacyTreatmentTable
{
    LegacyKeyedRecords Records { get; }

    /// <summary>
    /// The duplicate group of each of <paramref name="recordIds"/> that is a live member of one with a live primary,
    /// keyed by the id named.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, ServedGroup>> ServedGroupsAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> recordIds, CancellationToken ct);

    /// <summary><see cref="ILegacyTreatmentTable.ServeAsync"/> of any part of <paramref name="rows"/>, with no read for each part.</summary>
    Task<Func<IReadOnlyList<FetchedRecord>, IReadOnlyList<FetchedRecord?>>> ServingOfAsync(
        NocturneDbContext context, IReadOnlyList<FetchedRecord> rows, CancellationToken ct);

    /// <summary>
    /// The records <see cref="ILegacyTreatmentTable.InRangeAsync"/> reads over a window, bounds inclusive, that carry
    /// one of <paramref name="correlationIds"/>.
    /// </summary>
    Task<IReadOnlyList<FetchedRecord>> InWindowByCorrelationAsync(
        NocturneDbContext context,
        IReadOnlyCollection<Guid> correlationIds,
        DateTime? from,
        DateTime? to,
        bool includeDeleted,
        CancellationToken ct
    );

    /// <summary>The type this table's records are linked as in duplicate groups, or null when they never are.</summary>
    RecordType? LinkedAs { get; }

    /// <summary>
    /// The live records reads hide as copies that start in a window, bounds inclusive, and those that carry one of
    /// <paramref name="correlationIds"/>. One can be in both.
    /// </summary>
    IQueryable<Guid> HiddenIds(
        NocturneDbContext context, IReadOnlyCollection<Guid> correlationIds, DateTime? from, DateTime? to);

    /// <summary>
    /// The duplicate groups of <paramref name="records"/> whose live primary reads hide, though its link says they show
    /// it. There are none while the flags agree with the links.
    /// </summary>
    Task<IReadOnlyList<HiddenPrimary>> HiddenPrimariesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> records, CancellationToken ct);
}

/// <summary>What to do with the repository of one keyed table, whose record type the caller does not name.</summary>
internal interface IKeyedRepositoryReader<out TResult>
{
    TResult Read<TRecord>(ILegacyKeyedRepository<TRecord> repository) where TRecord : class, IV4Record;
}

/// <summary>The stored records of one <see cref="ILegacyKeyedTreatmentTable"/>, through its repository.</summary>
internal abstract class LegacyKeyedRecords
{
    /// <summary>The live records stored under any of <paramref name="legacyIds"/>.</summary>
    internal abstract Task<IReadOnlyList<IV4Record>> GetByLegacyIdsAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<string> legacyIds, CancellationToken ct);

    /// <summary>The live records among <paramref name="ids"/>.</summary>
    internal abstract Task<IReadOnlyList<IV4Record>> GetByIdsAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>Hands this table's repository to <paramref name="reader"/>, typed by its record.</summary>
    internal abstract TResult ReadRepository<TResult>(
        LegacyTreatmentRepositories repositories, IKeyedRepositoryReader<TResult> reader);

    /// <summary>The record <paramref name="key"/> names in this table, or none.</summary>
    internal abstract Task<IV4Record?> FindAsync(LegacyTreatmentRepositories repositories, LegacyRecordKey key, CancellationToken ct);

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetHeldLegacyIdsAsync"/>
    internal abstract Task<HeldLegacyIds> GetHeldLegacyIdsAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<string> legacyIds, CancellationToken ct);

    /// <summary>The deleted records this table holds under <paramref name="id"/>.</summary>
    internal abstract Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(
        LegacyTreatmentRepositories repositories, string id, CancellationToken ct);

    internal abstract Task DeleteAsync(LegacyTreatmentRepositories repositories, IV4Record record, CancellationToken ct);

    internal abstract Task UpdateAsync(LegacyTreatmentRepositories repositories, IV4Record record, CancellationToken ct);

    /// <summary>
    /// This table's records correlated by any of <paramref name="correlationIds"/>, in one read; a table outside
    /// <see cref="LegacyTreatmentTables.CorrelatedTables"/> holds none. Hidden copies are among them.
    /// </summary>
    internal abstract Task<IReadOnlyList<CorrelatedRecord<IV4Record>>> CorrelatedAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<Guid> correlationIds, CancellationToken ct);

    /// <summary>
    /// The records any of <paramref name="objectIds"/> could name by a key other than
    /// <see cref="LegacyRecordKey.LegacyIdHash"/>, in one read, for <see cref="Pick"/> to resolve.
    /// </summary>
    internal abstract Task<IReadOnlyList<IV4Record>> FindServedAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<string> objectIds, CancellationToken ct);

    /// <summary>The record of <paramref name="found"/> <see cref="FindAsync"/> resolves <paramref name="key"/> to, or none.</summary>
    internal abstract IV4Record? Pick(IReadOnlyList<IV4Record> found, LegacyRecordKey key);
}

/// <summary>
/// The stored records of one <see cref="ILegacyKeyedTreatmentTable"/> through its repository; a
/// <c>served</c> filter leaves out a record found that is not served as a treatment.
/// </summary>
internal sealed class LegacyKeyedRecords<TRecord>(
    Func<LegacyTreatmentRepositories, ILegacyKeyedRepository<TRecord>> repository,
    Func<LegacyTreatmentRepositories, IReadOnlyCollection<Guid>, CancellationToken, Task<IEnumerable<CorrelatedRecord<TRecord>>>>? correlated = null,
    Func<TRecord, bool>? served = null
) : LegacyKeyedRecords
    where TRecord : class, IV4Record
{
    internal override async Task<IReadOnlyList<IV4Record>> GetByLegacyIdsAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<string> legacyIds, CancellationToken ct) =>
        [.. await repository(repositories).GetByLegacyIdsAsync(legacyIds, ct)];

    internal override async Task<IReadOnlyList<IV4Record>> GetByIdsAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        [.. await repository(repositories).GetByIdsAsync(ids, ct)];

    internal override TResult ReadRepository<TResult>(
        LegacyTreatmentRepositories repositories, IKeyedRepositoryReader<TResult> reader) =>
        reader.Read(repository(repositories));

    internal override async Task<IV4Record?> FindAsync(
        LegacyTreatmentRepositories repositories, LegacyRecordKey key, CancellationToken ct) =>
        await key.FindInAsync(repository(repositories), ct) is { } record && (served?.Invoke(record) ?? true)
            ? record
            : null;

    internal override Task<HeldLegacyIds> GetHeldLegacyIdsAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<string> legacyIds, CancellationToken ct) =>
        repository(repositories).GetHeldLegacyIdsAsync(legacyIds, ct);

    internal override Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(
        LegacyTreatmentRepositories repositories, string id, CancellationToken ct) =>
        repository(repositories).GetTombstonesAsync(id, ct);

    internal override Task DeleteAsync(LegacyTreatmentRepositories repositories, IV4Record record, CancellationToken ct) =>
        repository(repositories).DeleteAsync(record.Id, WriteOrigin.Live, ct);

    internal override Task UpdateAsync(LegacyTreatmentRepositories repositories, IV4Record record, CancellationToken ct) =>
        repository(repositories).UpdateAsync(record.Id, (TRecord)record, WriteOrigin.Live, ct);

    internal override async Task<IReadOnlyList<CorrelatedRecord<IV4Record>>> CorrelatedAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<Guid> correlationIds, CancellationToken ct) =>
        correlated is null || correlationIds.Count == 0
            ? []
            : [.. (await correlated(repositories, correlationIds, ct)).Select(c => new CorrelatedRecord<IV4Record>(c.Record, c.IsCopy))];

    internal override async Task<IReadOnlyList<IV4Record>> FindServedAsync(
        LegacyTreatmentRepositories repositories, IReadOnlyCollection<string> objectIds, CancellationToken ct) =>
        [.. await repository(repositories).GetByServedIdsAsync(objectIds, ct)];

    internal override IV4Record? Pick(IReadOnlyList<IV4Record> found, LegacyRecordKey key) =>
        key.Resolve(found) is TRecord record && (served?.Invoke(record) ?? true) ? record : null;
}

/// <inheritdoc cref="ILegacyTreatmentTable"/>
internal sealed class LegacyTreatmentTable<TRecord, TEntity>(
    Func<LegacyTreatmentRepositories, ILegacyKeyedRepository<TRecord>> repository,
    Func<NocturneDbContext, IQueryable<TEntity>> table,
    Func<TEntity, TRecord> toRecord,
    Func<TRecord, CarbFoodIndex, Treatment> project,
    Func<NocturneDbContext, DateTime?, DateTime?, CancellationToken, Task<long>>? count = null,
    Func<LegacyTreatmentRepositories, IReadOnlyCollection<Guid>, CancellationToken, Task<IEnumerable<CorrelatedRecord<TRecord>>>>? correlated = null,
    Expression<Func<TEntity, bool>>? served = null,
    Func<LegacyTreatmentRepositories, LegacyTreatmentRange, CancellationToken, Task<IReadOnlyList<HistoryRecord<TRecord>>>>? inRange = null,
    Expression<Func<TEntity, bool>>? partOfDose = null
) : ILegacyKeyedTreatmentTable
    where TRecord : class, IV4Record
    where TEntity : class, ISystemTimestamped, IDuplicateFlagged, ILegacyIdentified, IObservationTimestamped, IWriterStamped
{
    /// <inheritdoc />
    public string RecordType { get; } = typeof(TRecord).Name;

    /// <summary>
    /// The rows a legacy client may read: <c>served</c> of the table, else all of it. A table with
    /// <c>served</c> gives <c>inRange</c>, the repository's window read over the same rows,
    /// so a page holds as many rows as it would without the others.
    /// </summary>
    private IQueryable<TEntity> Table(NocturneDbContext context) =>
        served is null ? table(context) : table(context).Where(served);

    /// <summary>The rows a correlation joins to a dose: <c>partOfDose</c> of the table, else all a client may read.</summary>
    private IQueryable<TEntity> Correlated(NocturneDbContext context) =>
        partOfDose is null ? Table(context) : Table(context).Where(partOfDose);

    /// <inheritdoc />
    public Type Model => typeof(TRecord);

    /// <inheritdoc />
    public async Task<long> CountAsync(
        LegacyTreatmentRepositories repositories, NocturneDbContext context, DateTime? from, DateTime? to,
        ILogger logger, CancellationToken ct) =>
        count is null
            ? await repository(repositories).CountAsync(from, to, null, null, ct)
            : await count(context, from, to, ct);

    /// <inheritdoc />
    public LegacyKeyedRecords Records { get; } = new LegacyKeyedRecords<TRecord>(repository, correlated);

    /// <inheritdoc />
    public IQueryable<string> TreatmentKeys(NocturneDbContext context) =>
        Table(context)
            .Where(e => EF.Property<string?>(e, nameof(IV4Record.LegacyId)) != null)
            .Select(e => EF.Property<string>(e, nameof(IV4Record.LegacyId)));

    /// <inheritdoc />
    public IQueryable<LegacyWireIdLookups.KeyedRow> SystemDeleted(
        NocturneDbContext context, IReadOnlyCollection<(string Id, Guid Low, Guid High)> ranges) =>
        LegacyWireIdLookups.SystemDeleted(Table(context), ranges);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> InRangeAsync(
        LegacyTreatmentRepositories repositories,
        NocturneDbContext context,
        LegacyTreatmentRange range,
        CancellationToken ct
    )
    {
        if (inRange is not null)
        {
            var served = await inRange(repositories, range, ct);
            return served.Select(row => Fetch(row.Record, row.Deleted)).ToList();
        }

        if (range.IncludeDeleted)
        {
            var rows = await repository(repositories).GetIncludingDeletedAsync(
                range.From, range.To, source: null, range.Limit, range.Descending, ct);
            return rows.Select(row => Fetch(row.Record, row.Deleted)).ToList();
        }

        var records = await repository(repositories).GetAsync(
            range.From, range.To, device: null, source: null, range.Limit, offset: 0, range.Descending, ct);
        return records.Select(Fetch).ToList();
    }

    /// <inheritdoc />
    /// <remarks>
    /// Reads the rows the repository's window read shows, as <see cref="LiveAsync"/> does, in the
    /// order it reads them.
    /// </remarks>
    public async Task<IReadOnlyList<FetchedRecord>> AtAsync(
        NocturneDbContext context,
        IReadOnlyCollection<DateTime> instants,
        int limit,
        CancellationToken ct
    )
    {
        var entities = await At(context, instants).ToListAsync(ct);

        return LegacyTreatmentTables.FirstAtEach(entities, e => e.Timestamp, limit)
            .Select(e => Fetch(toRecord(e))).ToList();
    }

    /// <inheritdoc />
    IQueryable ILegacyTreatmentLookup.AtQuery(NocturneDbContext context, IReadOnlyCollection<DateTime> instants) =>
        At(context, instants);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> UploadsAtAsync(
        NocturneDbContext context, IReadOnlyCollection<DateTime> instants, CancellationToken ct) =>
        [.. (await Table(context).AsNoTracking().AtInstants(instants).InObservationOrder(descending: true).ToListAsync(ct)).Select(Fetch)];

    private IQueryable<TEntity> At(NocturneDbContext context, IReadOnlyCollection<DateTime> instants)
    {
        return Table(context)
            .AsNoTracking()
            .ExcludeDuplicates()
            .AtInstants(instants)
            .InObservationOrder(descending: true);
    }

    internal FetchedRecord Fetch(TRecord record) => Fetch(record, deleted: false);

    private FetchedRecord Fetch(TRecord record, bool deleted) =>
        new(this, record, record.Id, record.CreatedAt, record.ModifiedAt, deleted);

    private FetchedRecord Fetch(TEntity entity)
    {
        var record = toRecord(entity);
        return new(this, record, record.Id, record.CreatedAt, entity.SysUpdatedAt, entity.DeletedAt is not null);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> ModifiedSinceAsync(
        NocturneDbContext context,
        long cursorMills,
        int limit,
        ILogger logger,
        CancellationToken ct
    )
    {
        var entities = await HistoryPage.GetAsync(
            context,
            Table(context).IncludingDeleted().AsNoTracking().ExcludeDuplicatesKeepingDeleted().ToldToLoops(),
            e => e.SysUpdatedAt,
            e => e.Id,
            cursorMills,
            limit,
            logger,
            RecordType,
            ct);

        return entities.Select(Fetch).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> LiveByCorrelationAsync(
        NocturneDbContext context,
        IReadOnlyCollection<Guid> correlationIds,
        CancellationToken ct
    )
    {
        var ids = correlationIds.Select(id => (Guid?)id).ToList();
        return await LiveAsync(
            Correlated(context), e => ids.Contains(EF.Property<Guid?>(e, nameof(IV4Record.CorrelationId))), ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<FetchedRecord>> InWindowByCorrelationAsync(
        NocturneDbContext context,
        IReadOnlyCollection<Guid> correlationIds,
        DateTime? from,
        DateTime? to,
        bool includeDeleted,
        CancellationToken ct
    )
    {
        var ids = correlationIds.Select(id => (Guid?)id).ToList();
        var rows = includeDeleted ? Correlated(context).IncludingDeleted() : Correlated(context);
        return context.LookUpPlannedForAsync<IReadOnlyList<FetchedRecord>>(
            ids.Count,
            async token =>
            [
                .. (await rows
                    .AsNoTracking()
                    .ExcludeDuplicates()
                    .InWindow(from, to)
                    .Where(e => ids.Contains(EF.Property<Guid?>(e, nameof(IV4Record.CorrelationId))))
                    .ToListAsync(token)).Select(Fetch),
            ],
            ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> LiveByTreatmentKeyAsync(
        NocturneDbContext context,
        IReadOnlyCollection<string> treatmentKeys,
        CancellationToken ct
    )
    {
        var keys = LegacyIdCase.LookupForms(treatmentKeys);
        return await LiveAsync(
            Table(context), e => keys.Contains(EF.Property<string?>(e, nameof(IV4Record.LegacyId))!), ct);
    }

    /// <inheritdoc />
    public RecordType? LinkedAs => DuplicateGroupServing.LinkedAs<TEntity>();

    /// <inheritdoc />
    public IQueryable<Guid> HiddenIds(
        NocturneDbContext context, IReadOnlyCollection<Guid> correlationIds, DateTime? from, DateTime? to)
    {
        var hidden = Table(context).AsNoTracking().Where(e => e.IsDuplicate);
        var inWindow = hidden.InWindow(from, to).Select(e => e.Id);
        if (correlationIds.Count == 0)
            return inWindow;

        var ids = correlationIds.Select(id => (Guid?)id).ToList();
        return inWindow.Concat(
            hidden.Where(e => ids.Contains(EF.Property<Guid?>(e, nameof(IV4Record.CorrelationId)))).Select(e => e.Id));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HiddenPrimary>> HiddenPrimariesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> records, CancellationToken ct) =>
    [
        .. (await DuplicateGroupServing.GroupsOfAsync<TEntity>(context, records, ct))
            .Where(group => group.Primary.IsDuplicate)
            .Select(group => new HiddenPrimary(
                toRecord(group.Primary).CorrelationId,
                [.. group.Members.Where(m => !m.IsDuplicate).Select(m => (m.Timestamp, Fetch(m)))])),
    ];

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> WithCopiesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        var ids = await DuplicateGroupServing.WithLinkedAsync<TEntity>(context, recordIds, ct);
        var entities = await Table(context).IncludingDeleted().AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(ct);
        return entities.Select(Fetch).ToList();
    }

    private async Task<IReadOnlyList<FetchedRecord>> LiveAsync(
        IQueryable<TEntity> rows, Expression<Func<TEntity, bool>> filter, CancellationToken ct)
    {
        var entities = await rows
            .AsNoTracking()
            .ExcludeDuplicates()
            .Where(filter)
            .ToListAsync(ct);

        return entities.Select(Fetch).ToList();
    }

    /// <inheritdoc />
    public Treatment Project(object record, CarbFoodIndex foods) => project((TRecord)record, foods);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord?>> ServeAsync(
        NocturneDbContext context, IReadOnlyList<FetchedRecord> rows, CancellationToken ct) =>
        (await ServingOfAsync(context, rows, ct))(rows);

    /// <inheritdoc />
    public async Task<Func<IReadOnlyList<FetchedRecord>, IReadOnlyList<FetchedRecord?>>> ServingOfAsync(
        NocturneDbContext context, IReadOnlyList<FetchedRecord> rows, CancellationToken ct)
    {
        var groups = await DuplicateGroupServing.LiveGroupsAsync<TEntity>(context, [.. rows.Select(r => r.Id).Distinct()], ct);
        return part =>
        [
            .. part.Zip(
                DuplicateGroupServing.Serve([.. part.Select(r => (TRecord)r.Record)], groups, toRecord),
                (row, record) => record is null
                    ? (FetchedRecord?)null
                    : row with { Record = record.Record, ServedAs = record.ServedAsAnother ? ServedId(record.Id, record.LegacyId, IsExtendedBolus(record.Record)) : null }),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, ServedGroup>> ServedGroupsAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        var named = recordIds.ToHashSet();
        var groups = new Dictionary<Guid, ServedGroup>();
        foreach (var group in await DuplicateGroupServing.GroupsOfAsync<TEntity>(context, recordIds, ct))
        {
            var served = new ServedGroup(
                group.Primary.Id, group.Identity.Id,
                new TreatmentCopies(
                    ServedId(group.Identity.Id, group.Identity.LegacyId, IsExtendedBolus(toRecord(group.Identity))),
                    group.Members.ToDictionary(m => m.Id, m => ServedId(m.Id, m.LegacyId, IsExtendedBolus(toRecord(m))))));
            foreach (var member in group.Members.Where(m => named.Contains(m.Id)))
                groups[member.Id] = served;
        }

        return groups;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ShownCopies>> CopiesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> rows, IReadOnlySet<Guid> inserted, CancellationToken ct) =>
    [
        .. (await DuplicateGroupServing.GroupsOfAsync<TEntity>(context, rows, ct))
            .Select(g => new ShownCopies(
                Fetch(g.Primary), [.. g.Members.Select(Fetch)], FilledBy(g, inserted),
                HasStored: g.Members.Any(m => !inserted.Contains(m.Id)))),
    ];

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowBeforeDelete>> BeforeDeleteAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> deleted, IReadOnlySet<Guid> copies, CancellationToken ct) =>
    [
        .. (await DuplicateGroupServing.BeforeDeleteAsync<TEntity>(context, deleted, copies, serves: null, ct))
            .Select(before => new RowBeforeDelete(
                Fetch(before.Shown) with
                {
                    Deleted = false,
                    ServedAs = before.Identity == before.Shown ? null : ServedId(before.Identity.Id, before.Identity.LegacyId, IsExtendedBolus(toRecord(before.Identity))),
                },
                before.Left.Where(row => !row.IsDuplicate).Select(row => (FetchedRecord?)Fetch(row)).FirstOrDefault(),
                [.. before.Members.Where(row => row.DeletedAt is not null && row != before.Shown).Select(Fetch)],
                before.Left.Contains(before.Shown)
                    && FilledFrom(before.Shown, before.Members) != FilledFrom(before.Shown, before.Left))),
    ];

    /// <inheritdoc />
    public Task<IReadOnlyList<FetchedRecord>> LiveByIdAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        LiveAsync(Table(context), e => ids.Contains(e.Id), ct);

    private static bool IsExtendedBolus(TRecord record) => record is TempBasal { ExtendedBolusRate: not null };

    private static string ServedId(Guid id, string? legacyId, bool extendedBolus) =>
        typeof(TRecord) == typeof(TempBasal) && !extendedBolus ? TempBasalToTreatmentMapper.ServedId(id, legacyId) : id.ToString();

    /// <summary>A stored double can be NaN or infinite, which the default options refuse to write.</summary>
    private static readonly JsonSerializerOptions AnyNumber =
        new() { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>Whether the treatment <paramref name="group"/> is served as differs without its <paramref name="inserted"/> copies.</summary>
    private bool FilledBy(LiveDuplicateGroup<TEntity> group, IReadOnlySet<Guid> inserted)
    {
        var copies = group.Members.Where(m => m.Id != group.Primary.Id).ToList();
        var stored = copies.Where(c => !inserted.Contains(c.Id)).ToList();
        return stored.Count < copies.Count && FilledFrom(group.Primary, copies) != FilledFrom(group.Primary, stored);
    }

    /// <summary>The treatment <paramref name="shown"/> is served as when the others of <paramref name="members"/> fill it.</summary>
    private string FilledFrom(TEntity shown, IEnumerable<TEntity> members)
    {
        var record = toRecord(shown);
        DuplicateCopyFill.Fill(record, [.. members.Where(m => m.Id != shown.Id).Select(toRecord)]);
        return JsonSerializer.Serialize(project(record, CarbFoodIndex.Empty), AnyNumber);
    }
}

/// <summary>
/// The <see cref="StateSpan"/>s of one category that <see cref="TreatmentDecomposer"/> wrote from a
/// legacy treatment, read back as that treatment. Their <see cref="StateSpanEntity.SysUpdatedAt"/> is the
/// modification stamp a history read pages on; <see cref="StateSpanEntity.UpdatedAt"/> is the edit time a person sees.
/// </summary>
internal sealed class LegacyStateSpanTable(
    StateSpanCategory category,
    Expression<Func<StateSpanEntity, bool>> fromTreatment,
    Func<StateSpanEntity, IDictionary<string, object>?, Treatment> project
) : ILegacyTreatmentTable
{
    private readonly string _category = category.ToString();

    /// <inheritdoc />
    public string RecordType { get; } = $"{nameof(StateSpan)}.{category}";

    /// <inheritdoc />
    public Type Model => typeof(StateSpan);

    internal StateSpanCategory Category => category;

    /// <inheritdoc />
    public Task<long> CountAsync(
        LegacyTreatmentRepositories repositories, NocturneDbContext context, DateTime? from, DateTime? to,
        ILogger logger, CancellationToken ct) =>
        LegacyTreatmentTables.GuardedAsync(
            this, logger, () => ReadVisibleAsync(context, InWindow(context, from, to), (spans, token) => spans.LongCountAsync(token), ct), 0L);

    /// <summary>
    /// Every served span of this category, duplicate copies included: the id lookups and the bulk
    /// writes reach each copy, as the record tables' do.
    /// </summary>
    internal IQueryable<StateSpanEntity> Rows(NocturneDbContext context) =>
        Served(context.StateSpans.AsNoTracking());

    /// <summary>The spans of <paramref name="spans"/> in this category.</summary>
    internal IEnumerable<StateSpanEntity> Of(IEnumerable<StateSpanEntity> spans) => spans.Where(s => s.Category == _category);

    /// <summary>
    /// <paramref name="read"/> over the served spans of <paramref name="rows"/> a read shows, one per duplicate
    /// group (<see cref="DuplicateGroupServing.ReadShownOnceAsync{TResult}"/>).
    /// </summary>
    private Task<TResult> ReadVisibleAsync<TResult>(
        NocturneDbContext context, IQueryable<StateSpanEntity> rows,
        Func<IQueryable<StateSpanEntity>, CancellationToken, Task<TResult>> read, CancellationToken ct) =>
        DuplicateGroupServing.ReadShownOnceAsync(context, rows, Rows(context), keepDeleted: false, read, ct);

    /// <inheritdoc />
    public IQueryable<string> TreatmentKeys(NocturneDbContext context) => Rows(context).Select(s => s.LegacyId!);

    /// <inheritdoc />
    public IQueryable<LegacyWireIdLookups.KeyedRow> SystemDeleted(
        NocturneDbContext context, IReadOnlyCollection<(string Id, Guid Low, Guid High)> ranges) =>
        LegacyWireIdLookups.SystemDeleted(Served(context.StateSpans), ranges);

    private IQueryable<StateSpanEntity> Served(IQueryable<StateSpanEntity> spans) =>
        spans.Where(s => s.Category == _category).Where(fromTreatment);

    /// <summary>Whether this table serves <paramref name="span"/>, as a condition to join with other tables'.</summary>
    internal Expression ServesCondition(ParameterExpression span)
    {
        Expression<Func<StateSpanEntity, bool>> inCategory = s => s.Category == _category;
        return Expression.AndAlso(
            ReplacingExpressionVisitor.Replace(inCategory.Parameters[0], span, inCategory.Body),
            ReplacingExpressionVisitor.Replace(fromTreatment.Parameters[0], span, fromTreatment.Body));
    }

    /// <summary>Served spans starting inside the window, bounds inclusive, duplicate copies included.</summary>
    internal IQueryable<StateSpanEntity> InWindow(NocturneDbContext context, DateTime? from, DateTime? to) =>
        Rows(context).InWindow(s => s.StartTimestamp, from, to);

    internal FetchedRecord Fetched(StateSpanEntity span) =>
        new(this, span, span.Id, span.CreatedAt, span.SysUpdatedAt, span.DeletedAt is not null);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> InRangeAsync(
        LegacyTreatmentRepositories repositories,
        NocturneDbContext context,
        LegacyTreatmentRange range,
        CancellationToken ct
    )
    {
        var rows = range.IncludeDeleted ? Served(context.StateSpans.IncludingDeleted().AsNoTracking()) : Rows(context);
        var spans = await DuplicateGroupServing.ReadShownPageAsync(
            context,
            rows.InWindow(s => s.StartTimestamp, range.From, range.To),
            Rows(context),
            keepDeleted: false,
            new ShownPage(s => s.StartTimestamp, range.Descending, range.Limit),
            (shown, token) => InStartOrder(shown, range.Descending).Take(range.Limit).ToListAsync(token),
            ct);

        return spans.Select(Fetched).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> AtAsync(
        NocturneDbContext context,
        IReadOnlyCollection<DateTime> instants,
        int limit,
        CancellationToken ct
    )
    {
        var spans = await ReadVisibleAsync(
            context, Rows(context).AtInstants(instants), (shown, token) => InStartOrder(shown, descending: true).ToListAsync(token), ct);

        return LegacyTreatmentTables.FirstAtEach(spans, s => s.StartTimestamp, limit).Select(Fetched).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> UploadsAtAsync(
        NocturneDbContext context, IReadOnlyCollection<DateTime> instants, CancellationToken ct) =>
        [.. (await InStartOrder(Rows(context).AtInstants(instants), descending: true).ToListAsync(ct)).Select(Fetched)];

    /// <inheritdoc />
    /// <remarks>As it runs when no copy is shown: which copies are shown is read before it.</remarks>
    IQueryable ILegacyTreatmentLookup.AtQuery(NocturneDbContext context, IReadOnlyCollection<DateTime> instants) =>
        InStartOrder(DuplicateGroupServing.ShownAmong(Rows(context).AtInstants(instants), keepDeleted: false, []), descending: true);

    internal static IOrderedQueryable<StateSpanEntity> InStartOrder(IQueryable<StateSpanEntity> spans, bool descending) =>
        (descending ? spans.OrderByDescending(s => s.StartTimestamp) : spans.OrderBy(s => s.StartTimestamp))
            .ThenBy(s => s.Id);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> ModifiedSinceAsync(
        NocturneDbContext context,
        long cursorMills,
        int limit,
        ILogger logger,
        CancellationToken ct
    )
    {
        // The horizon is read outside a transaction (HistoryHorizon), and the shown-once read may open one.
        using var horizon = HistoryHorizon.Share();
        await HistoryHorizon.GetAsync(context, logger, ct);
        var from = HistoryPage.From(cursorMills);
        var spans = await DuplicateGroupServing.ReadShownPageAsync(
            context,
            Served(context.StateSpans.IncludingDeleted().AsNoTracking()).ToldToLoops().Where(s => s.SysUpdatedAt >= from),
            Rows(context),
            keepDeleted: true,
            new ShownPage(s => s.SysUpdatedAt, Descending: false, limit, HistoryPage.Through),
            (shown, token) => HistoryPage.GetAsync(context, shown, s => s.SysUpdatedAt, s => s.Id, cursorMills, limit, logger, RecordType, token),
            ct);

        return spans.Select(Fetched).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> WithCopiesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        var ids = await DuplicateGroupServing.WithLinkedAsync<StateSpanEntity>(context, recordIds, ct);
        var spans = await Served(context.StateSpans.IncludingDeleted().AsNoTracking()).Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        return spans.Select(Fetched).ToList();
    }

    /// <inheritdoc />
    /// <remarks>A span carries no correlation, so it is never a meal's partner.</remarks>
    public Task<IReadOnlyList<FetchedRecord>> LiveByCorrelationAsync(
        NocturneDbContext context,
        IReadOnlyCollection<Guid> correlationIds,
        CancellationToken ct
    ) => Task.FromResult<IReadOnlyList<FetchedRecord>>([]);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> LiveByTreatmentKeyAsync(
        NocturneDbContext context,
        IReadOnlyCollection<string> treatmentKeys,
        CancellationToken ct
    )
    {
        var keys = LegacyIdCase.LookupForms(treatmentKeys);
        var spans = await ReadVisibleAsync(
            context, Rows(context).Where(s => keys.Contains(s.LegacyId!)), (shown, token) => shown.ToListAsync(token), ct);
        return spans.Select(Fetched).ToList();
    }

    /// <inheritdoc />
    public Treatment Project(object record, CarbFoodIndex foods)
    {
        var span = (StateSpanEntity)record;
        var metadata = StateSpanMapper.ToDomainModel(span).Metadata;

        var treatment = project(span, metadata);
        treatment.Id = span.Id.ToString();
        treatment.LegacyId = span.LegacyId;
        treatment.RecordId = span.Id;
        treatment.Mills = span.StartTimestamp.ToMills();
        LegacyTreatmentTables.RestoreServedFields(treatment, metadata);
        return treatment;
    }

    /// <inheritdoc />
    /// <remarks>A span is served as it is stored, under its group's identity (<see cref="DuplicateGroupServing.ServeRowsAsync"/>).</remarks>
    public async Task<IReadOnlyList<FetchedRecord?>> ServeAsync(
        NocturneDbContext context, IReadOnlyList<FetchedRecord> rows, CancellationToken ct)
    {
        var served = await DuplicateGroupServing.ServeRowsAsync(context, [.. rows.Select(r => (StateSpanEntity)r.Record)], ct);
        return
        [
            .. rows.Zip(served, (row, span) => span is null
                ? (FetchedRecord?)null
                : row with { Record = span.Record, ServedAs = span.ServedAsAnother ? span.Id.ToString() : null }),
        ];
    }

    /// <summary>
    /// The span a by-id read, edit or delete naming each of <paramref name="recordIds"/> reaches, keyed by
    /// the id named (<see cref="DuplicateGroupServing.ReachedSpansAsync"/> over the spans this table serves).
    /// </summary>
    internal Task<IReadOnlyDictionary<Guid, StateSpanEntity>> ReachedAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> recordIds, CancellationToken ct) =>
        DuplicateGroupServing.ReachedSpansAsync(context, recordIds, Rows(context), ct);

    /// <summary>
    /// The span an upload naming each of <paramref name="recordIds"/> writes, keyed by the id named: the span itself
    /// when this table serves it, else the one <see cref="ReachedAsync"/> finds, since a client that names a span no
    /// treatment wrote knows it only as the group.
    /// </summary>
    internal async Task<IReadOnlyDictionary<Guid, StateSpanEntity>> UploadedAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        Guid[] ids = [.. recordIds.Distinct()];
        if (ids.Length == 0)
            return new Dictionary<Guid, StateSpanEntity>();

        var spans = await context.LookUpPlannedForAsync(
            ids.Length, token => Rows(context).Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, token), ct);
        Guid[] rest = [.. ids.Where(id => !spans.ContainsKey(id))];
        foreach (var (id, span) in await ReachedAsync(context, rest, ct))
            spans[id] = span;
        return spans;
    }

    /// <inheritdoc />
    /// <remarks>A span is never filled. A member this table does not serve was never sent to a client.</remarks>
    public async Task<IReadOnlyList<ShownCopies>> CopiesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> rows, IReadOnlySet<Guid> inserted, CancellationToken ct)
    {
        var groups = await DuplicateGroupServing.GroupsOfAsync<StateSpanEntity>(context, rows, ct);
        if (groups.Count == 0)
            return [];

        var reached = await ReachedAsync(context, [.. groups.Select(g => g.Primary.Id)], ct);
        Guid[] memberIds = [.. groups.SelectMany(g => g.Members.Select(m => m.Id))];
        var served = (await Rows(context).Where(s => memberIds.Contains(s.Id)).ToListAsync(ct)).ToDictionary(s => s.Id);
        return
        [
            .. groups.Where(g => reached.ContainsKey(g.Primary.Id))
                .Select(g => new ShownCopies(
                    Fetched(reached[g.Primary.Id]),
                    [.. g.Members.Where(m => served.ContainsKey(m.Id)).Select(m => Fetched(served[m.Id]))],
                    Filled: false,
                    HasStored: g.Members.Any(m => !inserted.Contains(m.Id)))),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> LiveByIdAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        [.. (await ReadVisibleAsync(
            context, Rows(context).Where(s => ids.Contains(s.Id)), (shown, token) => shown.ToListAsync(token), ct)).Select(Fetched)];

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowBeforeDelete>> BeforeDeleteAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> deleted, IReadOnlySet<Guid> copies, CancellationToken ct)
    {
        var before = await DuplicateGroupServing.BeforeDeleteAsync<StateSpanEntity>(context, deleted, copies, Served, ct);
        var left = await ReachedAsync(context, [.. before.SelectMany(b => b.Left.Take(1)).Select(s => s.Id)], ct);
        return
        [
            .. before.Select(b => new RowBeforeDelete(
                Fetched(b.Shown) with { Deleted = false, ServedAs = b.Identity.Id == b.Shown.Id ? null : b.Identity.Id.ToString() },
                b.Left.Count > 0 && left.TryGetValue(b.Left[0].Id, out var reached) ? Fetched(reached) : null,
                Hidden: [])),
        ];
    }
}

/// <summary>
/// The lookups of the span <paramref name="tables"/> as one statement for all of them, where each table asks two of
/// its own: a write looks a treatment up several times, and mostly finds no span.
/// </summary>
/// <remarks>
/// Only a duplicate copy needs deciding whether it is shown (<see cref="DuplicateGroupServing.ReadShownOnceAsync{TResult}"/>),
/// against the spans its own table serves, so a table one is found in reads for itself.
/// </remarks>
internal sealed class LegacyStateSpanLookup(IReadOnlyList<LegacyStateSpanTable> tables) : ILegacyTreatmentLookup
{
    private readonly string[] _categories = [.. tables.Select(table => table.Category.ToString())];

    private readonly Expression<Func<StateSpanEntity, bool>> _served = ServedByAny(tables);

    /// <inheritdoc />
    public string RecordType => nameof(StateSpan);

    /// <summary>Every served span, duplicate copies included.</summary>
    internal IQueryable<StateSpanEntity> Rows(NocturneDbContext context) =>
        context.StateSpans.AsNoTracking().Where(_served);

    /// <summary>
    /// Every live span of the tables' categories, served or not: an id may name a span its table does not serve
    /// whose duplicate group it does serve (<see cref="DuplicateGroupServing.ReachedSpansAsync"/>).
    /// </summary>
    internal IQueryable<StateSpanEntity> Named(NocturneDbContext context) =>
        context.StateSpans.AsNoTracking().Where(s => _categories.Contains(s.Category));

    /// <summary>The deleted served spans.</summary>
    internal IQueryable<StateSpanEntity> Tombstones(NocturneDbContext context) =>
        context.StateSpans.IncludingDeleted().AsNoTracking().Where(s => s.DeletedAt != null).Where(_served);

    /// <inheritdoc />
    public Task<IReadOnlyList<FetchedRecord>> AtAsync(
        NocturneDbContext context, IReadOnlyCollection<DateTime> instants, int limit, CancellationToken ct) =>
        ReadAsync(
            AtInstants(context, instants),
            spans => LegacyTreatmentTables.FirstAtEach(spans, s => s.StartTimestamp, limit),
            table => table.AtAsync(context, instants, limit, ct),
            ct);

    /// <inheritdoc />
    IQueryable ILegacyTreatmentLookup.AtQuery(NocturneDbContext context, IReadOnlyCollection<DateTime> instants) =>
        AtInstants(context, instants);

    private IQueryable<StateSpanEntity> AtInstants(NocturneDbContext context, IReadOnlyCollection<DateTime> instants) =>
        LegacyStateSpanTable.InStartOrder(Rows(context).AtInstants(instants), descending: true);

    /// <inheritdoc />
    public Task<IReadOnlyList<FetchedRecord>> LiveByTreatmentKeyAsync(
        NocturneDbContext context, IReadOnlyCollection<string> treatmentKeys, CancellationToken ct)
    {
        var keys = LegacyIdCase.LookupForms(treatmentKeys);
        return ReadAsync(
            Rows(context).Where(s => keys.Contains(s.LegacyId!)),
            spans => spans,
            table => table.LiveByTreatmentKeyAsync(context, treatmentKeys, ct),
            ct);
    }

    /// <summary>
    /// <paramref name="rows"/> in the order of the tables, as each table reads them: those <paramref name="take"/> takes
    /// of its own, or what it <paramref name="reads"/> itself when one of them is a copy.
    /// </summary>
    private async Task<IReadOnlyList<FetchedRecord>> ReadAsync(
        IQueryable<StateSpanEntity> rows,
        Func<IEnumerable<StateSpanEntity>, IEnumerable<StateSpanEntity>> take,
        Func<LegacyStateSpanTable, Task<IReadOnlyList<FetchedRecord>>> reads,
        CancellationToken ct)
    {
        var spans = await rows.ToListAsync(ct);
        var found = new List<FetchedRecord>();
        foreach (var table in tables)
        {
            var own = table.Of(spans).ToList();
            found.AddRange(own.Exists(s => s.IsDuplicate) ? await reads(table) : take(own).Select(table.Fetched));
        }

        return found;
    }

    private static Expression<Func<StateSpanEntity, bool>> ServedByAny(IReadOnlyList<LegacyStateSpanTable> tables)
    {
        var span = Expression.Parameter(typeof(StateSpanEntity), "s");
        return Expression.Lambda<Func<StateSpanEntity, bool>>(
            tables.Select(table => table.ServesCondition(span)).Aggregate(Expression.OrElse), span);
    }
}

/// <summary>
/// The <see cref="ProfileActivation"/>s <see cref="TreatmentDecomposer"/> wrote from a legacy
/// treatment, read back as that treatment under the activation's own id. A connector's activations
/// carry no legacy id and are not served, as the Profile spans they replace were not.
/// </summary>
internal sealed class LegacyProfileActivationTable : ILegacyKeyedTreatmentTable
{
    /// <inheritdoc />
    /// <remarks>An activation is never linked as a duplicate.</remarks>
    public Task<IReadOnlyList<ShownCopies>> CopiesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> rows, IReadOnlySet<Guid> inserted, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ShownCopies>>([]);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowBeforeDelete>> BeforeDeleteAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> deleted, IReadOnlySet<Guid> copies, CancellationToken ct)
    {
        var rows = await Served(context.ProfileActivations.IncludingDeleted().AsNoTracking())
            .Where(a => deleted.Contains(a.Id) && a.DeletedAt != null)
            .ToListAsync(ct);
        return [.. rows.Select(row => new RowBeforeDelete(Fetched(context, row) with { Deleted = false }, Left: null, Hidden: []))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> LiveByIdAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        [.. (await Rows(context).Where(a => ids.Contains(a.Id)).ToListAsync(ct)).Select(row => Fetched(context, row))];

    /// <inheritdoc />
    public string RecordType => nameof(ProfileActivation);

    /// <inheritdoc />
    public Type Model => typeof(ProfileActivation);

    /// <inheritdoc />
    public Task<long> CountAsync(
        LegacyTreatmentRepositories repositories, NocturneDbContext context, DateTime? from, DateTime? to,
        ILogger logger, CancellationToken ct) => LegacyTreatmentTables.GuardedAsync(this, logger, () => InWindow(context, from, to).LongCountAsync(ct), 0L);

    /// <inheritdoc />
    /// <remarks>Only an activation <see cref="Served"/> as a treatment is found.</remarks>
    public LegacyKeyedRecords Records { get; } = new LegacyKeyedRecords<ProfileActivation>(
        repositories => repositories.ProfileActivations, served: activation => activation.LegacyId is { Length: > 0 });

    /// <inheritdoc />
    public IQueryable<string> TreatmentKeys(NocturneDbContext context) => Rows(context).Select(a => a.LegacyId!);

    /// <inheritdoc />
    public IQueryable<LegacyWireIdLookups.KeyedRow> SystemDeleted(
        NocturneDbContext context, IReadOnlyCollection<(string Id, Guid Low, Guid High)> ranges) =>
        LegacyWireIdLookups.SystemDeleted(context.ProfileActivations, ranges);

    internal static IQueryable<ProfileActivationEntity> Served(IQueryable<ProfileActivationEntity> rows) =>
        rows.Where(a => a.LegacyId != null);

    internal static IQueryable<ProfileActivationEntity> Rows(NocturneDbContext context) =>
        Served(context.ProfileActivations.AsNoTracking());

    /// <summary>Activations starting inside the window, bounds inclusive; deleted ones too when <paramref name="includeDeleted"/>.</summary>
    internal static IQueryable<ProfileActivationEntity> InWindow(
        NocturneDbContext context, DateTime? from, DateTime? to, bool includeDeleted = false)
    {
        var rows = includeDeleted ? Served(context.ProfileActivations.IncludingDeleted().AsNoTracking()) : Rows(context);
        return rows.InWindow(from, to);
    }

    private FetchedRecord Fetched(NocturneDbContext context, ProfileActivationEntity entity) =>
        new(this, ProfileActivationMapper.ToDomainModelFor(entity, context.HistoryClamped), entity.Id, entity.SysCreatedAt, entity.SysUpdatedAt,
            entity.DeletedAt is not null);

    private const int LatestSwitchPageSize = 50;

    // Bounds the step over activations served as something else; Nightscout's read has no cap.
    private const int LatestSwitchMaxPages = 20;

    /// <summary>
    /// The newest activation in the window that serves as a Profile Switch of zero duration, read
    /// in pages off <c>ix_profile_activations_tenant_start_timestamp</c> so an activation served as
    /// something else, or with a duration, is stepped over without reading the whole window.
    /// </summary>
    internal async Task<IReadOnlyList<FetchedRecord>> LatestSwitchAsync(
        NocturneDbContext context, DateTime from, DateTime to, CancellationToken ct)
    {
        for (var page = 0; page < LatestSwitchMaxPages; page++)
        {
            var rows = await InStartOrder(InWindow(context, from, to), descending: true)
                .Skip(page * LatestSwitchPageSize)
                .Take(LatestSwitchPageSize)
                .ToListAsync(ct);

            foreach (var row in rows.Select(row => Fetched(context, row)))
            {
                var treatment = LegacyTreatmentTables.ProjectProfileActivation((ProfileActivation)row.Record);
                if (treatment.EventType == TreatmentTypes.ProfileSwitch && treatment.Duration == 0)
                    return [row];
            }

            if (rows.Count < LatestSwitchPageSize)
                break;
        }

        return [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> InRangeAsync(
        LegacyTreatmentRepositories repositories,
        NocturneDbContext context,
        LegacyTreatmentRange range,
        CancellationToken ct
    )
    {
        var rows = await InStartOrder(InWindow(context, range.From, range.To, range.IncludeDeleted), range.Descending)
            .Take(range.Limit)
            .ToListAsync(ct);

        return rows.Select(row => Fetched(context, row)).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> AtAsync(
        NocturneDbContext context,
        IReadOnlyCollection<DateTime> instants,
        int limit,
        CancellationToken ct
    )
    {
        var rows = await At(context, instants).ToListAsync(ct);

        return LegacyTreatmentTables.FirstAtEach(rows, a => a.Timestamp, limit).Select(row => Fetched(context, row)).ToList();
    }

    /// <inheritdoc />
    IQueryable ILegacyTreatmentLookup.AtQuery(NocturneDbContext context, IReadOnlyCollection<DateTime> instants) =>
        At(context, instants);

    /// <inheritdoc />
    /// <remarks>An activation is never linked as a duplicate.</remarks>
    public async Task<IReadOnlyList<FetchedRecord>> UploadsAtAsync(
        NocturneDbContext context, IReadOnlyCollection<DateTime> instants, CancellationToken ct) =>
        [.. (await At(context, instants).ToListAsync(ct)).Select(row => Fetched(context, row))];

    private static IQueryable<ProfileActivationEntity> At(
        NocturneDbContext context, IReadOnlyCollection<DateTime> instants)
    {
        return InStartOrder(Rows(context).AtInstants(instants), descending: true);
    }

    private static IOrderedQueryable<ProfileActivationEntity> InStartOrder(
        IQueryable<ProfileActivationEntity> rows, bool descending) =>
        (descending ? rows.OrderByDescending(a => a.Timestamp) : rows.OrderBy(a => a.Timestamp))
            .ThenBy(a => a.Id);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> ModifiedSinceAsync(
        NocturneDbContext context,
        long cursorMills,
        int limit,
        ILogger logger,
        CancellationToken ct
    )
    {
        var rows = await HistoryPage.GetAsync(
            context,
            Served(context.ProfileActivations.IncludingDeleted().AsNoTracking()).ToldToLoops(),
            a => a.SysUpdatedAt, a => a.Id, cursorMills, limit, logger, RecordType, ct);

        return rows.Select(row => Fetched(context, row)).ToList();
    }

    /// <inheritdoc />
    /// <remarks>An activation is never linked as a duplicate.</remarks>
    public async Task<IReadOnlyList<FetchedRecord>> WithCopiesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> recordIds, CancellationToken ct)
    {
        var rows = await Served(context.ProfileActivations.IncludingDeleted().AsNoTracking())
            .Where(a => recordIds.Contains(a.Id)).ToListAsync(ct);
        return rows.Select(row => Fetched(context, row)).ToList();
    }

    /// <inheritdoc />
    /// <remarks>An activation is never a meal's partner.</remarks>
    public Task<IReadOnlyList<FetchedRecord>> LiveByCorrelationAsync(
        NocturneDbContext context,
        IReadOnlyCollection<Guid> correlationIds,
        CancellationToken ct
    ) => Task.FromResult<IReadOnlyList<FetchedRecord>>([]);

    /// <inheritdoc />
    /// <remarks>An activation is never a meal's partner.</remarks>
    public Task<IReadOnlyList<FetchedRecord>> InWindowByCorrelationAsync(
        NocturneDbContext context,
        IReadOnlyCollection<Guid> correlationIds,
        DateTime? from,
        DateTime? to,
        bool includeDeleted,
        CancellationToken ct
    ) => Task.FromResult<IReadOnlyList<FetchedRecord>>([]);

    /// <inheritdoc />
    public RecordType? LinkedAs => null;

    /// <inheritdoc />
    public IQueryable<Guid> HiddenIds(
        NocturneDbContext context, IReadOnlyCollection<Guid> correlationIds, DateTime? from, DateTime? to) =>
        context.ProfileActivations.Where(_ => false).Select(a => a.Id);

    /// <inheritdoc />
    public Task<IReadOnlyList<HiddenPrimary>> HiddenPrimariesAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> records, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<HiddenPrimary>>([]);

    /// <inheritdoc />
    public async Task<IReadOnlyList<FetchedRecord>> LiveByTreatmentKeyAsync(
        NocturneDbContext context,
        IReadOnlyCollection<string> treatmentKeys,
        CancellationToken ct
    )
    {
        var keys = LegacyIdCase.LookupForms(treatmentKeys);
        var rows = await Rows(context).Where(a => keys.Contains(a.LegacyId!)).ToListAsync(ct);
        return rows.Select(row => Fetched(context, row)).ToList();
    }

    /// <inheritdoc />
    public Treatment Project(object record, CarbFoodIndex foods) =>
        LegacyTreatmentTables.ProjectProfileActivation((ProfileActivation)record);

    /// <inheritdoc />
    /// <remarks>Activations are not deduplicated, so each is served as itself.</remarks>
    public Task<IReadOnlyList<FetchedRecord?>> ServeAsync(
        NocturneDbContext context, IReadOnlyList<FetchedRecord> rows, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<FetchedRecord?>>([.. rows.Select(r => (FetchedRecord?)r)]);

    /// <inheritdoc />
    public Task<Func<IReadOnlyList<FetchedRecord>, IReadOnlyList<FetchedRecord?>>> ServingOfAsync(
        NocturneDbContext context, IReadOnlyList<FetchedRecord> rows, CancellationToken ct) =>
        Task.FromResult<Func<IReadOnlyList<FetchedRecord>, IReadOnlyList<FetchedRecord?>>>(part => [.. part.Select(row => (FetchedRecord?)row)]);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Guid, ServedGroup>> ServedGroupsAsync(
        NocturneDbContext context, IReadOnlyCollection<Guid> recordIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, ServedGroup>>(new Dictionary<Guid, ServedGroup>());
}

/// <summary>
/// Every V4 record type the legacy treatment projection covers, and the assembly of a fetched page
/// into legacy <see cref="Treatment"/> shapes. Order is significant: it fixes the order equal-timestamp
/// treatments appear in, which survives the stable sort each read surface finishes with.
/// </summary>
internal static class LegacyTreatmentTables
{
    /// <summary>
    /// Loop override fields with no <see cref="Treatment"/> property, kept and served with their JSON
    /// type. NightscoutKit and LoopFollow read <c>correctionRange</c> as a number array, and LoopFollow
    /// draws an override without one at <c>[targetBottom, targetTop]</c>, which Loop never uploads.
    /// </summary>
    internal static readonly string[] UploadedOverrideFields = ["correctionRange", "remoteAddress"];

    internal static readonly IReadOnlyList<LegacyStateSpanTable> StateSpanTableDefinitions =
    [
        new(StateSpanCategory.Override,
            StateSpanOrigin.WrittenFromTreatment,
            (s, metadata) =>
            {
                var uploadedEventType = metadata.TryReadString(UploadedEventTypeKey);
                return new Treatment
                {
                    EventType = uploadedEventType ?? TreatmentTypes.TemporaryOverride,
                    RawTimestamp = TreatmentUploadedTimestamp.OfSpan(metadata)
                        ?? (uploadedEventType is null
                            ? JsonSerializer.SerializeToElement(NightscoutKitTimestamp(s.StartTimestamp))
                            : null),
                    Duration = UploadedDuration(metadata)
                        ?? (metadata.TryReadString("durationType") == "indefinite" ? null : DurationMinutes(s)),
                    DurationIsUploaded = UploadedDuration(metadata) is not null,
                    DurationInMilliseconds = UploadedMilliseconds(metadata),
                    Reason = metadata.TryReadString("reason"),
                    ReasonDisplay = metadata.TryReadString("reasonDisplay"),
                    TargetTop = (double?)metadata.TryReadDecimal("targetTop"),
                    TargetBottom = (double?)metadata.TryReadDecimal("targetBottom"),
                    InsulinNeedsScaleFactor = (double?)metadata.TryReadDecimal("insulinNeedsScaleFactor"),
                    DurationType = metadata.TryReadString("durationType"),
                    AdditionalProperties = UploadedFields(metadata, UploadedOverrideFields),
                };
            }),
        new(StateSpanCategory.Exercise,
            StateSpanOrigin.WrittenFromTreatment,
            (s, metadata) => new Treatment
            {
                EventType = TreatmentTypes.Exercise,
                Duration = UploadedDuration(metadata) ?? DurationMinutes(s),
                DurationIsUploaded = UploadedDuration(metadata) is not null,
                DurationInMilliseconds = UploadedMilliseconds(metadata),
            }),
        new(StateSpanCategory.TemporaryTarget,
            s => s.LegacyId != null
                && EF.Functions.JsonExists(s.MetadataJson!, StateSpanMetadataExtensions.UtcOffsetKey),
            (s, metadata) => new Treatment
            {
                EventType = metadata.TryReadString(UploadedEventTypeKey) ?? TreatmentTypes.TemporaryTarget,
                Duration = UploadedDuration(metadata)
                    ?? (TemporaryTargetStates.IsCancelled(s.State) ? 0 : DurationMinutes(s)),
                DurationIsUploaded = UploadedDuration(metadata) is not null,
                DurationInMilliseconds = UploadedMilliseconds(metadata),
                TargetTop = (double?)metadata.TryReadDecimal("targetTop"),
                TargetBottom = (double?)metadata.TryReadDecimal("targetBottom"),
                Reason = metadata.TryReadString("reason"),
                Units = metadata.TryReadString("units"),
            }),
        new(StateSpanCategory.LoopSuspension,
            StateSpanOrigin.WrittenFromTreatment,
            (_, metadata) => new Treatment
            {
                EventType = TreatmentTypes.OpenApsOffline,
                Duration = UploadedDuration(metadata),
                DurationIsUploaded = UploadedDuration(metadata) is not null,
                DurationInMilliseconds = UploadedMilliseconds(metadata),
                OriginalDuration = metadata.TryReadInt64(ProfileSpanMetadata.OriginalDurationKey),
                Reason = metadata.TryReadString("reason"),
                AdditionalProperties = UploadedFields(metadata, OfflineMarkers.UploadedFields),
            }),
    ];

    /// <summary>
    /// One table per category of <see cref="StateSpanCategories.TreatmentSpans"/>, in its order. A category
    /// without a definition, or a definition without a category, fails when the type loads.
    /// </summary>
    internal static readonly IReadOnlyList<LegacyStateSpanTable> StateSpanTables =
        StateSpanTableDefinitions.Count == StateSpanCategories.TreatmentSpans.Count
            ? [.. StateSpanCategories.TreatmentSpans
                .Select(category => StateSpanTableDefinitions.Single(table => table.Category == category))]
            : throw new InvalidOperationException(
                "StateSpanTableDefinitions and StateSpanCategories.TreatmentSpans name different categories.");

    /// <summary>The lookups of <see cref="StateSpanTables"/>, read together.</summary>
    internal static readonly LegacyStateSpanLookup StateSpanLookup = new(StateSpanTables);

    internal static readonly LegacyProfileActivationTable ProfileActivationTable = new();

    /// <summary>Whether a state span the decomposer wrote is read back as the treatment, under the span's id.</summary>
    internal static bool ServesStateSpan(StateSpan span) =>
        span.OriginalId is not null && StateSpanTables.Any(table => table.Category == span.Category);

    /// <summary>The treatment ids every live record other than a Note was written under.</summary>
    private static IQueryable<string> TreatmentKeysOfRecords(NocturneDbContext context) =>
        All.Where(table => table.Model != typeof(Note))
            .Select(table => table.TreatmentKeys(context))
            .Aggregate(Queryable.Concat);

    /// <summary>
    /// The Notes a treatment's <c>notes</c> wrote beside the record it is served as, which serves
    /// them as its own <c>notes</c> (<see cref="Assemble"/>): one treatment, served once. A state
    /// span's or activation's treatment wrote one only before <see cref="NotesKey"/> was kept on it.
    /// </summary>
    internal static IQueryable<NoteEntity> NotesServedWithAnotherRecord(NocturneDbContext context) =>
        NotesKeyedBy(context.Notes, TreatmentKeysOfRecords(context));

    /// <summary>
    /// The Notes of <paramref name="source"/> a treatment wrote beside one of <paramref name="spans"/>,
    /// served as the span's <c>notes</c> (<see cref="NotesServedWithAnotherRecord"/>).
    /// </summary>
    internal static IQueryable<NoteEntity> NotesServedWithSpans(
        NocturneDbContext context, string source, IQueryable<StateSpanEntity> spans) =>
        NotesKeyedBy(context.Notes.Where(n => n.DataSource == source), spans.Select(s => s.LegacyId!));

    /// <summary>
    /// The Notes beside one of <paramref name="spans"/> that a delete of the span takes with it: those of
    /// <paramref name="source"/> (<see cref="NotesServedWithSpans"/>) and those with no data source, which
    /// is what a v1 upload that sent none stores beside its span, and which stays beside a span the connector has
    /// since claimed or one an earlier build stored under its <c>enteredBy</c>.
    /// </summary>
    internal static IQueryable<NoteEntity> NotesDeletedWithSpans(
        NocturneDbContext context, string? source, IQueryable<StateSpanEntity> spans) =>
        NotesKeyedBy(context.Notes.Where(n => n.DataSource == source || n.DataSource == null), spans.Select(s => s.LegacyId!));

    /// <summary>
    /// The Notes of <paramref name="notes"/> whose legacy id is one of <paramref name="keys"/>, a uuid in
    /// either table in the case its uploader sent until the legacy id backfill job reaches it
    /// (<see cref="LegacyIdCase.LookupForms(string)"/>).
    /// </summary>
    /// <remarks>
    /// A uuid is compared in lower case on both sides, in one semi-join. An exact arm and a case arm
    /// joined by OR are left as two subplans, hashed only while the tenant's keys fit in
    /// <c>work_mem</c> and otherwise run again for every Note.
    /// </remarks>
    private static IQueryable<NoteEntity> NotesKeyedBy(IQueryable<NoteEntity> notes, IQueryable<string> keys)
    {
        var caseFolded = keys.Select(k => Regex.IsMatch(k, LegacyIdCase.UuidShapedPattern) ? k.ToLower() : k);
        return notes.Where(n => n.LegacyId != null && caseFolded.Contains(
            Regex.IsMatch(n.LegacyId, LegacyIdCase.UuidShapedPattern) ? n.LegacyId.ToLower() : n.LegacyId));
    }

    /// <summary>
    /// The first <paramref name="limit"/> of <paramref name="newestFirst"/> at each instant, in the order
    /// it was read.
    /// </summary>
    /// <remarks>
    /// The limit is applied here, not in SQL: a per-instant limit in SQL is a correlated subquery that
    /// SQLite cannot run, or a <c>ROW_NUMBER()</c> window that PostgreSQL runs over the tenant's whole
    /// table. The read is bounded by the rows that share exactly the instants asked for, which is few.
    /// </remarks>
    internal static IEnumerable<TRow> FirstAtEach<TRow>(
        IEnumerable<TRow> newestFirst, Func<TRow, DateTime> timestamp, int limit) =>
        newestFirst.GroupBy(timestamp).SelectMany(atInstant => atInstant.Take(limit));

    /// <summary>
    /// Every state span <see cref="StateSpanTables"/> serves that starts inside the window, bounds
    /// inclusive, as one tracked-entity query a bulk update can run against.
    /// </summary>
    internal static IQueryable<StateSpanEntity> ServedStateSpansInWindow(
        NocturneDbContext context, DateTime? from, DateTime? to) =>
        TrackedSpans(context, table => table.InWindow(context, from, to));

    /// <summary>
    /// Every state span <see cref="StateSpanTables"/> serves that <paramref name="source"/> wrote,
    /// as one tracked-entity query a bulk update can run against.
    /// </summary>
    internal static IQueryable<StateSpanEntity> ServedStateSpansFromSource(NocturneDbContext context, string source) =>
        TrackedSpans(context, table => table.Rows(context).Where(s => s.Source == source));

    /// <summary>
    /// Open and indefinite spans, plus Trio overrides through one reconcile interval after expiry.
    /// </summary>
    internal static IQueryable<StateSpanEntity> OpenStateSpansFromSource(
        NocturneDbContext context, string source, DateTime now)
    {
        var trioCutoff = now.AddHours(-1); // Matches the Nightscout connector's FullReconcileEvery.
        Expression<Func<StateSpanEntity, bool>> running = s => s.EndTimestamp == null
            || (s.Category == nameof(StateSpanCategory.Override) && s.StartTimestamp <= now && s.EndTimestamp > trioCutoff
                && EF.Functions.JsonContains(s.MetadataJson!, TrioExerciseJson));
        Expression<Func<StateSpanEntity, bool>> indefinite = s =>
            EF.Functions.JsonContains(s.MetadataJson!, IndefiniteOverrideJson)
            && (!EF.Functions.JsonExists(s.MetadataJson!, StateSpanMetadataExtensions.UploadedDurationKey)
                || EF.Functions.JsonContains(s.MetadataJson!, NoUploadedDurationJson));

        var span = running.Parameters[0];
        var cancelled = TemporaryTargetStates.IsCancelledExpression;
        var notCancelled = Expression.Not(ReplacingExpressionVisitor.Replace(
            cancelled.Parameters[0], Expression.Property(span, nameof(StateSpanEntity.State)), cancelled.Body));
        var open = Expression.OrElse(
            Expression.AndAlso(running.Body, notCancelled),
            ReplacingExpressionVisitor.Replace(indefinite.Parameters[0], span, indefinite.Body));
        return ServedStateSpansFromSource(context, source).Where(Expression.Lambda<Func<StateSpanEntity, bool>>(open, span));
    }

    /// <summary>The spans with an end that <see cref="OpenStateSpansFromSource"/> leaves out.</summary>
    internal static IQueryable<StateSpanEntity> ClosedStateSpansFromSource(
        NocturneDbContext context, string source, DateTime now)
    {
        var open = OpenStateSpansFromSource(context, source, now).Select(s => s.Id);
        return ServedStateSpansFromSource(context, source).Where(s => s.EndTimestamp != null && !open.Contains(s.Id));
    }

    internal const string TrioExerciseJson = $$"""{"{{UploadedEventTypeKey}}":"{{TreatmentTypes.Exercise}}"}""";

    private const string IndefiniteOverrideJson = """{"durationType":"indefinite"}""";

    private const string NoUploadedDurationJson =
        $$"""{"{{StateSpanMetadataExtensions.UploadedDurationKey}}":0}""";

    private static IQueryable<StateSpanEntity> TrackedSpans(
        NocturneDbContext context, Func<LegacyStateSpanTable, IQueryable<StateSpanEntity>> rows)
    {
        var served = StateSpanTables
            .Select(table => rows(table).Select(s => s.Id))
            .Aggregate(Queryable.Concat);
        return context.StateSpans.Where(s => served.Contains(s.Id));
    }

    /// <summary>
    /// The newest record serving as <paramref name="eventType"/> in the window, bounds inclusive, or
    /// none: a device event off <c>ix_device_events_tenant_event_type_timestamp</c>, or a zero-duration
    /// Profile Switch off <see cref="LegacyProfileActivationTable.LatestSwitchAsync"/>.
    /// </summary>
    internal static async Task<IReadOnlyList<FetchedRecord>> LatestOfTypeAsync(
        LegacyTreatmentRepositories repositories,
        NocturneDbContext context,
        string eventType,
        DateTime from,
        DateTime to,
        CancellationToken ct)
    {
        if (eventType == TreatmentTypes.ProfileSwitch)
            return await ProfileActivationTable.LatestSwitchAsync(context, from, to, ct);

        if (!TreatmentTypeMaps.DeviceEventTypeMap.TryGetValue(eventType, out var type))
            return [];

        var latest = await repositories.DeviceEvents.GetLatestByEventTypeAsync(type, to, ct);
        if (latest is null || latest.Timestamp < from)
            return [];

        return [DeviceEventTable.Fetch(latest)];
    }

    private static readonly LegacyTreatmentTable<DeviceEvent, DeviceEventEntity> DeviceEventTable = new(
        repositories => repositories.DeviceEvents,
        c => c.DeviceEvents, DeviceEventMapper.ToDomainModel,
        (r, _) => ProjectDeviceEvent(r));

    internal static readonly IReadOnlyList<ILegacyTreatmentTable> All =
    [
        new LegacyTreatmentTable<Bolus, BolusEntity>(
            repositories => repositories.Boluses,
            c => c.Boluses, BolusMapper.ToDomainModel,
            (r, _) => ProjectCorrectionBolus(r),
            correlated: (repositories, ids, ct) => repositories.Boluses.GetCorrelatedAsync(ids, ct)),
        new LegacyTreatmentTable<CarbIntake, CarbIntakeEntity>(
            repositories => repositories.CarbIntakes,
            c => c.CarbIntakes, CarbIntakeMapper.ToDomainModel,
            (r, foods) => ProjectCarbCorrection(r, foods.For(r.Id)),
            CountCarbIntakesServedApartAsync,
            async (repositories, ids, ct) => (await repositories.CarbIntakes.GetCorrelatedAsync(ids, ct))
                .Where(c => FoodLogCarbs.ServedToLoops(c.Record.SyncIdentifier)),
            CarbIntakeRepository.ServedToLoops,
            (repositories, range, ct) => repositories.CarbIntakes.GetServedToLoopsAsync(
                range.From, range.To, range.Limit, range.Descending, range.IncludeDeleted, ct)),
        new LegacyTreatmentTable<BGCheck, BGCheckEntity>(
            repositories => repositories.BGChecks,
            c => c.BGChecks, BGCheckMapper.ToDomainModel,
            (r, _) => ProjectBgCheck(r)),
        new LegacyTreatmentTable<Note, NoteEntity>(
            repositories => repositories.Notes,
            c => c.Notes, NoteMapper.ToDomainModel,
            (r, _) => ProjectNote(r),
            CountNotesServedApartAsync),
        DeviceEventTable,
        new LegacyTreatmentTable<TempBasal, TempBasalEntity>(
            repositories => repositories.TempBasals,
            c => c.TempBasals, TempBasalMapper.ToDomainModel,
            (r, _) => TempBasalToTreatmentMapper.ToTreatment(r),
            CountTempBasalsServedApartAsync,
            (repositories, ids, ct) => repositories.TempBasals.GetCorrelatedExtendedBolusesAsync(ids, ct),
            partOfDose: TempBasalRepository.IsExtendedBolus),
        new LegacyTreatmentTable<BolusCalculation, BolusCalculationEntity>(
            repositories => repositories.BolusCalculations,
            c => c.BolusCalculations, BolusCalculationMapper.ToDomainModel,
            (r, _) => ProjectBolusCalculation(r),
            CountCalculationsServedApartAsync,
            (repositories, ids, ct) => repositories.BolusCalculations.GetCorrelatedAsync(ids, ct)),
        .. StateSpanTables,
        ProfileActivationTable,
    ];

    /// <summary><see cref="All"/>, in its order, as a lookup reads them: the span tables together.</summary>
    internal static readonly IReadOnlyList<ILegacyTreatmentLookup> Lookups =
    [
        .. All.TakeWhile(table => table is not LegacyStateSpanTable),
        StateSpanLookup,
        .. All.SkipWhile(table => table is not LegacyStateSpanTable).Where(table => table is not LegacyStateSpanTable),
    ];

    /// <summary>
    /// The keyed tables in the order a treatment id is resolved and a decomposed treatment is named
    /// by: a temp basal first, a bolus before the carb intake it heads a Meal Bolus with, and a Note
    /// last, since it is only its own treatment when nothing else was written under its id.
    /// </summary>
    internal static readonly IReadOnlyList<ILegacyKeyedTreatmentTable> ByServedPrecedence =
    [
        .. new[]
        {
            typeof(TempBasal), typeof(Bolus), typeof(CarbIntake), typeof(BGCheck), typeof(DeviceEvent),
            typeof(BolusCalculation), typeof(ProfileActivation), typeof(Note),
        }.Select(model => All.OfType<ILegacyKeyedTreatmentTable>().Single(table => table.Model == model)),
    ];

    /// <summary>
    /// The models a stored group's correlation id is taken from, first to last: a bolus first, a bolus
    /// calculation before a device event. A table this does not name comes after those it does.
    /// </summary>
    private static readonly Type[] CorrelationOrder =
    [
        typeof(Bolus), typeof(CarbIntake), typeof(BGCheck), typeof(Note), typeof(BolusCalculation),
        typeof(DeviceEvent), typeof(TempBasal), typeof(ProfileActivation),
    ];

    /// <summary>The place of <paramref name="model"/> in <see cref="CorrelationOrder"/>; a model it does not name sorts last.</summary>
    internal static int CorrelationRank(Type model) =>
        Array.IndexOf(CorrelationOrder, model) is var rank and >= 0 ? rank : int.MaxValue;

    /// <summary>The keyed tables in <see cref="CorrelationOrder"/>, which is also the order the rows stored under a treatment's id are read in.</summary>
    internal static readonly IReadOnlyList<ILegacyKeyedTreatmentTable> ByCorrelationPrecedence =
        [.. All.OfType<ILegacyKeyedTreatmentTable>().OrderBy(table => CorrelationRank(table.Model))];

    /// <summary>The keyed table of <typeparamref name="TRecord"/>.</summary>
    internal static ILegacyKeyedTreatmentTable KeyedTableOf<TRecord>() where TRecord : IV4Record =>
        ByServedPrecedence.Single(table => table.Model == typeof(TRecord));

    /// <summary>
    /// The Notes served as treatments of their own in the window, bounds inclusive: every Note but
    /// those <see cref="NotesServedWithAnotherRecord"/>.
    /// </summary>
    private static async Task<long> CountNotesServedApartAsync(
        NocturneDbContext context, DateTime? from, DateTime? to, CancellationToken ct) =>
        await VisibleInWindow(context.Notes, from, to).LongCountAsync(ct)
        - await VisibleInWindow(NotesServedWithAnotherRecord(context), from, to).LongCountAsync(ct);

    /// <summary>
    /// The carb intakes served as treatments of their own in the window, bounds inclusive: every
    /// carb intake but the one <see cref="PairMeals"/> serves as the half of each Meal Bolus. A
    /// correlation pairs once, when the window holds a bolus and a carb intake of it, so a pair split
    /// by the window edge counts as whichever half is inside and a further carb intake of the
    /// correlation counts on its own.
    /// </summary>
    private static async Task<long> CountCarbIntakesServedApartAsync(
        NocturneDbContext context, DateTime? from, DateTime? to, CancellationToken ct)
    {
        var carbs = VisibleInWindow(context.CarbIntakes.Where(CarbIntakeRepository.ServedToLoops), from, to);
        var boluses = VisibleInWindow(context.Boluses, from, to);
        var pairedMeals = carbs
            .Where(c => c.CorrelationId != null && boluses.Any(b => b.CorrelationId == c.CorrelationId))
            .Select(c => c.CorrelationId)
            .Distinct();

        return await carbs.LongCountAsync(ct) - await pairedMeals.LongCountAsync(ct);
    }

    private static async Task<long> CountCalculationsServedApartAsync(
        NocturneDbContext context, DateTime? from, DateTime? to, CancellationToken ct) =>
        await VisibleInWindow(context.BolusCalculations, from, to).LongCountAsync(ct)
        - await VisibleInWindow(CalculationsServedWithDose(context), from, to).LongCountAsync(ct);

    private static async Task<long> CountTempBasalsServedApartAsync(
        NocturneDbContext context, DateTime? from, DateTime? to, CancellationToken ct) =>
        await VisibleInWindow(context.TempBasals, from, to).LongCountAsync(ct)
        - await VisibleInWindow(ExtendedBolusesServedWithDose(context), from, to).LongCountAsync(ct);

    /// <summary>The extended boluses served as part of the bolus or carbs of their Combo Bolus, as a calculation is.</summary>
    internal static IQueryable<TempBasalEntity> ExtendedBolusesServedWithDose(NocturneDbContext context)
    {
        var doses = CorrelationsOfDoses(context);
        return context.TempBasals.Where(TempBasalRepository.IsExtendedBolus)
            .Where(t => t.CorrelationId != null && doses.Contains(t.CorrelationId));
    }

    /// <summary>
    /// Whether <paramref name="record"/> is served as part of the bolus or carbs of its correlation while there is one,
    /// and as a treatment of its own otherwise: a bolus calculation, or the extended part of a Combo Bolus.
    /// </summary>
    internal static bool IsPartOfDose(object record) => record is BolusCalculation or TempBasal { ExtendedBolusRate: not null };

    /// <summary>
    /// The bolus calculations served as part of the dose they were made for (<see cref="Assemble"/>): one treatment,
    /// served once, with the carbs of its carb intake and not those the calculation was given.
    /// </summary>
    /// <remarks>
    /// A dose that is a hidden copy holds its calculation too: the copy reads show in its place is the same dose, and
    /// the calculation beside it would count its carbs again.
    /// </remarks>
    internal static IQueryable<BolusCalculationEntity> CalculationsServedWithDose(NocturneDbContext context)
    {
        var doses = CorrelationsOfDoses(context);
        return context.BolusCalculations.Where(c => c.CorrelationId != null && doses.Contains(c.CorrelationId));
    }

    /// <summary>The correlation ids the live boluses and carb intakes hold, hidden copies included.</summary>
    internal static IQueryable<Guid?> CorrelationsOfDoses(NocturneDbContext context) =>
        context.Boluses.Where(b => b.CorrelationId != null).Select(b => b.CorrelationId)
            .Concat(context.CarbIntakes.Where(CarbIntakeRepository.ServedToLoops)
                .Where(c => c.CorrelationId != null).Select(c => c.CorrelationId));

    /// <summary>
    /// The correlation ids of the carb intakes whose delete holds against a re-send
    /// (<see cref="SoftDeleteDedupExtensions.UserTombstones{TEntity}(IQueryable{TEntity})"/>). A calculation left without its dose is served
    /// without the carbs it was given in the same upload, which that delete took away.
    /// </summary>
    internal static IQueryable<Guid?> CorrelationsOfCarbsTakenAway(NocturneDbContext context) =>
        context.CarbIntakes.UserTombstones().Where(CarbIntakeRepository.ServedToLoops)
            .Where(c => c.CorrelationId != null).Select(c => c.CorrelationId);

    /// <summary>
    /// The times of the newest <paramref name="count"/> boluses and temp basals reads show in the window, bounds
    /// inclusive, newest first.
    /// </summary>
    internal static IQueryable<DateTime> NewestDoseTimes(NocturneDbContext context, DateTime? from, DateTime? to, int count)
    {
        return Newest(context.Boluses).Concat(Newest(context.TempBasals)).OrderByDescending(at => at).Take(count);

        IQueryable<DateTime> Newest<TEntity>(IQueryable<TEntity> rows) where TEntity : class, IObservationTimestamped, IDuplicateFlagged =>
            rows.AsNoTracking().ExcludeDuplicates().InWindow(from, to).Select(e => e.Timestamp).OrderByDescending(at => at).Take(count);
    }

    private static IQueryable<TEntity> VisibleInWindow<TEntity>(IQueryable<TEntity> rows, DateTime? from, DateTime? to)
        where TEntity : class, IObservationTimestamped, IDuplicateFlagged =>
        rows.AsNoTracking().ExcludeDuplicates().InWindow(from, to);

    /// <summary>
    /// A <see cref="ProfileActivation"/> as the Profile Switch, or AAPS effective switch Note, it was
    /// uploaded as, from the span metadata <see cref="ProfileActivationLegacyFields.ToSpanMetadata"/>
    /// rebuilds.
    /// </summary>
    /// <remarks>
    /// A permanent switch a later one ended is served with a duration of zero, never the length it ran:
    /// a non-zero duration would read as a temporary switch. AAPS reads a v3 switch's length from
    /// <c>durationInMilliseconds</c> before <c>duration</c> (<c>TreatmentMapper.kt</c>), so both are served.
    /// </remarks>
    internal static Treatment ProjectProfileActivation(ProfileActivation activation)
    {
        var metadata = ProfileActivationLegacyFields.ToSpanMetadata(activation);
        var span = ProfileSpanMetadata.Parse(metadata);
        Treatment treatment;
        if (span.IsEffective)
        {
            treatment = EffectiveProfileSwitch.Project(span, activation.Mills);
        }
        else
        {
            var duration = UploadedDuration(metadata)
                ?? (activation.RequestedDurationMs is not null and not 0 and var requestedMs ? requestedMs / 60_000.0
                    : activation.EndTimestamp is not null ? 0 : null);
            treatment = new Treatment
            {
                EventType = TreatmentTypes.ProfileSwitch,
                Duration = duration,
                DurationIsUploaded = UploadedDuration(metadata) is not null,
                // The length the switch runs for, where an edit before SettleEditedLength left other milliseconds
                DurationInMilliseconds = (activation.RequestedDurationMs is > 0 ? activation.RequestedDurationMs : UploadedMilliseconds(metadata))
                    ?? (duration is { } minutes ? (long)Math.Round(minutes * 60_000) : null),
                Profile = span.ProfileName,
                ProfileJson = span.ProfileJson,
                Percentage = span.Percentage,
                Timeshift = span.UploadedTimeshift,
                CircadianPercentageProfile = span.CircadianPercentageProfile ? true : null,
                Reason = metadata.TryReadString("reason"),
                OriginalProfileName = span.OriginalProfileName,
                OriginalDuration = span.OriginalDuration,
            };
        }

        treatment.Id = activation.Id.ToString();
        treatment.LegacyId = activation.LegacyId;
        treatment.RecordId = activation.Id;
        treatment.Mills = activation.Mills;
        treatment.DataSource = activation.ServedDataSource;
        RestoreServedFields(treatment, metadata);
        if (UploadedAppFields.IsAaps(activation.App, activation.EnteredBy))
            AapsInsulin.Serve(treatment, activation.Snapshot?.Insulin);
        return treatment;
    }

    /// <summary>
    /// Sets the upload fields a span's or activation's metadata keeps for every treatment it is served
    /// as, as <c>TreatmentDecomposer.AddServedTreatmentFields</c> wrote them.
    /// </summary>
    internal static void RestoreServedFields(Treatment treatment, IDictionary<string, object>? metadata)
    {
        treatment.RawTimestamp ??= TreatmentUploadedTimestamp.OfSpan(metadata);
        UploadedAppFields.RestoreFromMetadata(treatment, metadata);
        treatment.Notes = metadata.TryReadString(NotesKey);
        treatment.SyncIdentifier = metadata.TryReadString(SyncIdentifierKey);
        treatment.InsulinType = metadata.TryReadString(InsulinTypeKey);
        treatment.UtcOffset = metadata.TryReadInt32(StateSpanMetadataExtensions.UtcOffsetKey);
        UploadedPumpFields.RestoreFromMetadata(treatment, metadata);
        TreatmentClientId.RestoreFromMetadata(treatment, metadata);
        UploadedRest.RestoreFromMetadata(treatment, metadata);
    }

    /// <summary>The models of <see cref="All"/>.</summary>
    internal static readonly IReadOnlySet<Type> Models = All.Select(table => table.Model).ToHashSet();

    /// <summary>The tables whose records pair into a Meal Bolus.</summary>
    internal static readonly IReadOnlyList<ILegacyKeyedTreatmentTable> MealTables =
        [KeyedTableOf<Bolus>(), KeyedTableOf<CarbIntake>()];

    /// <summary>The tables of the records <see cref="IsPartOfDose"/> names.</summary>
    internal static readonly IReadOnlyList<ILegacyKeyedTreatmentTable> DosePartTables =
        [KeyedTableOf<BolusCalculation>(), KeyedTableOf<TempBasal>()];

    /// <summary>The tables whose records of one correlation are served together: a meal's, and the parts of its dose.</summary>
    internal static readonly IReadOnlyList<ILegacyKeyedTreatmentTable> CorrelatedTables =
        [.. MealTables, .. DosePartTables];

    /// <summary>
    /// A read of one type the database provider cannot translate logs and yields
    /// <paramref name="fallback"/>, so the other types still serve. Any other failure, a cancellation
    /// included, propagates.
    /// </summary>
    internal static async Task<T> GuardedAsync<T>(
        ILegacyTreatmentLookup table, ILogger logger, Func<Task<T>> read, T fallback)
    {
        try
        {
            return await read();
        }
        catch (InvalidOperationException ex) when (ex is not ObjectDisposedException)
        {
            logger.LogError(ex, "Failed to fetch V4 records of type {Type} for legacy projection", table.RecordType);
            return fallback;
        }
    }

    /// <summary>
    /// Metadata key for the <c>timestamp</c> a span's treatment was uploaded with, served verbatim:
    /// NightscoutKit drops a treatment without one. See <see cref="TreatmentUploadedTimestamp"/>.
    /// </summary>
    internal const string UploadedTimestampKey = TreatmentUploadedTimestamp.Field;

    /// <summary>
    /// The <c>timestamp</c> served for an override that has no uploaded one (every override written
    /// before <see cref="UploadedTimestampKey"/> was kept): its start, in the fractional ISO 8601 form
    /// NightscoutKit's <c>TimeFormat</c> parses. Only
    /// overrides get one: Loop and Trio are their only uploaders, while AAPS uploads temporary targets
    /// and profile switches with no <c>timestamp</c> and reads that field as a number.
    /// </summary>
    private static string NightscoutKitTimestamp(DateTime start) =>
        IsoTimestamp.Format(DateTime.SpecifyKind(start, DateTimeKind.Utc));

    /// <summary>Metadata key for a span treatment's <c>notes</c>.</summary>
    internal const string NotesKey = "notes";

    /// <summary>Metadata key for the <c>syncIdentifier</c> NightscoutKit reads on every treatment.</summary>
    internal const string SyncIdentifierKey = UploadedSyncIdentifier.Key;

    /// <summary>Metadata key for the <c>insulinType</c> NightscoutKit reads on every treatment.</summary>
    internal const string InsulinTypeKey = "insulinType";

    private static Dictionary<string, object>? UploadedFields(
        IDictionary<string, object>? metadata, IEnumerable<string> keys)
    {
        if (metadata is null)
            return null;

        var fields = keys
            .Where(key => metadata.TryGetValue(key, out var value) && value is not null)
            .ToDictionary(key => key, key => metadata[key]);
        return fields.Count > 0 ? fields : null;
    }

    /// <summary>
    /// Metadata key for the <c>eventType</c> a temporary target or override was uploaded with when it is
    /// not "Temporary Target" or "Temporary Override": a Trio override's "Exercise".
    /// </summary>
    internal const string UploadedEventTypeKey = "eventType";

    /// <remarks>Spans written before the key was kept fall back to their stored end.</remarks>
    private static double? UploadedDuration(IDictionary<string, object>? metadata) =>
        (double?)metadata.TryReadDecimal(StateSpanMetadataExtensions.UploadedDurationKey);

    /// <remarks>
    /// Until <see cref="Treatment.SettleEditedLength"/> an edit of the minutes left the milliseconds it replaced, so
    /// milliseconds that say another length than the minutes are served as those.
    /// </remarks>
    private static long? UploadedMilliseconds(IDictionary<string, object>? metadata) =>
        metadata.TryReadInt64(UploadedLength.ExactKey) is not { } exact ? null
        : UploadedDuration(metadata) is { } minutes && UploadedLength.Disagree(exact, minutes) ? (long)(minutes * 60_000)
        : exact;

    private static double? DurationMinutes(StateSpanEntity span) =>
        span.EndTimestamp is { } end ? (end - span.StartTimestamp).TotalMinutes : null;

    private static readonly Dictionary<ILegacyTreatmentTable, int> Order =
        All.Select((table, index) => (table, index)).ToDictionary(x => x.table, x => x.index);

    /// <summary>Position in <see cref="All"/>, the tiebreak after the modification stamp.</summary>
    internal static int OrderOf(ILegacyTreatmentTable table) => Order[table];

    /// <summary>
    /// Turns a page of rows into legacy treatments: a bolus and a carb intake sharing a correlation
    /// become one Meal Bolus, and everything else projects through its own table. Pairing only ever
    /// sees the rows it is handed, so a page must be selected before it is assembled — see
    /// <see cref="V4ToLegacyProjectionService.GetProjectedTreatmentsModifiedSinceAsync"/>.
    /// </summary>
    /// <remarks>
    /// <c>notes</c> holds what is served of the Note a served record's treatment wrote beside it, by
    /// treatment id, served on the record over any copy a span keeps; see
    /// <see cref="NotesServedWithAnotherRecord"/>. A device event keeps the one copy of its notes,
    /// which its own V4 edits reach, so a Note written beside one before that is not served on it.
    /// <c>sites</c> holds the live <see cref="SitePlacement"/> of a device event, by event id, served
    /// as its <c>location</c> and <c>arrow</c>; an event with none is served neither.
    /// <c>parts</c> holds the records served as part of a dose (<see cref="IsPartOfDose"/>), each on the treatment of
    /// the dose <see cref="DoseOf"/> names, and <c>carbsTakenAway</c> the <see cref="CorrelationsOfCarbsTakenAway"/>.
    /// </remarks>
    internal static List<Treatment> Assemble(
        IReadOnlyList<FetchedRecord> rows,
        CarbFoodIndex foods,
        IReadOnlyDictionary<string, NoteBeside>? notes = null,
        IReadOnlyDictionary<string, NoteBeside>? deletedNotes = null,
        IReadOnlyDictionary<Guid, SiteState>? sites = null,
        IReadOnlyCollection<FetchedRecord>? parts = null,
        IReadOnlySet<Guid>? carbsTakenAway = null)
    {
        var treatments = new List<Treatment>();
        var joined = ByDose(rows, parts ?? []);
        var paired = PairMeals(rows, foods, notes, deletedNotes, joined, treatments);

        foreach (var row in rows)
        {
            if (paired.Contains(row.Record))
                continue;

            var treatment = row.Table.Project(row.Record, foods);
            if (row.Record is IV4Record record)
                UploadedBolusCalc.Restore(treatment, record.AdditionalProperties);
            if (row.Record is BolusCalculation { CorrelationId: { } correlationId } calculation
                && carbsTakenAway?.Contains(correlationId) == true && !CalculationCarbs.AreItsOwn(calculation))
            {
                treatment.Carbs = null;
                treatment.CarbsAreTakenAway = true;
            }
            if (row.Record is Bolus or CarbIntake)
                WithParts(treatment, (IV4Record)row.Record, joined);
            if (row.Record is not DeviceEvent)
                treatment = WithNotes(treatment, ServedKey(row.Record), row.Deleted, notes, deletedNotes);
            else if (sites is not null && sites.TryGetValue(((DeviceEvent)row.Record).Id, out var site))
                (treatment.Location, treatment.Arrow) = (SiteWire.LocationOf(site), SiteWire.ArrowOf(site));
            treatments.Add(Stamp(treatment, row.Created, row.Modified, row.Deleted));
        }

        return treatments;
    }

    /// <summary>
    /// The treatments the boluses, carb intakes, extended boluses and Notes of <paramref name="written"/>, records of one
    /// treatment as a write left them, are served as, without a read. An extended bolus is a treatment of its own only
    /// without a bolus or carbs, and a Note only when nothing else is left.
    /// </summary>
    internal static List<Treatment> AssembleWritten(IReadOnlyCollection<IV4Record> written)
    {
        var apart = written.All(record => record is Note);
        var hasDose = written.Any(record => record is Bolus or CarbIntake);
        var notes = written.OfType<Note>()
            .Where(note => note.LegacyId is not null)
            .GroupBy(note => note.LegacyId!, StringComparer.Ordinal)
            .ToDictionary(same => same.Key, same => NoteBeside.Of(same.First()), StringComparer.Ordinal);
        return Assemble(
            Fetched(written.Where(record => record is Bolus or CarbIntake || (apart && record is Note)
                || (!hasDose && record is TempBasal { ExtendedBolusRate: not null }))),
            CarbFoodIndex.Empty,
            notes,
            parts:
            [
                .. written.Where(IsPartOfDose)
                    .Select(p => new FetchedRecord(
                        DosePartTables.Single(table => table.Model == p.GetType()), p, p.Id, p.CreatedAt, p.ModifiedAt)),
            ]);
    }

    /// <summary>
    /// The treatment <paramref name="record"/>, a V4 record or a <see cref="StateSpan"/>, is served as when nothing is
    /// stored beside it, or null for one v1 and v3 do not serve.
    /// </summary>
    internal static Treatment? ProjectAlone(object record) => record switch
    {
        StateSpan span when ServesStateSpan(span) =>
            StateSpanTables.Single(t => t.Category == span.Category).Project(StateSpanMapper.ToEntity(span), CarbFoodIndex.Empty),
        IV4Record v4 when ByServedPrecedence.FirstOrDefault(table => table.Model == v4.GetType()) is { } table =>
            table.Project(v4, CarbFoodIndex.Empty),
        _ => null,
    };

    /// <summary>
    /// The treatments <paramref name="stored"/> holds, each as reads would serve it with no copy beside it, without its
    /// notes. A Note is one only when its treatment wrote nothing else.
    /// </summary>
    internal static List<Treatment> ProjectStored(StoredTreatmentRecords stored)
    {
        var treatments = new List<Treatment>();
        foreach (var written in stored.Records.GroupBy(record => record.LegacyId ?? record.Id.ToString(), StringComparer.Ordinal))
        {
            var apart = written.All(record => record is Note);
            var dosed = written.Any(record => record is Bolus or CarbIntake);
            treatments.AddRange(Assemble(
                Fetched(written.Where(record => record is Note ? apart : !(dosed && IsPartOfDose(record)))),
                CarbFoodIndex.Empty,
                parts: dosed ? Fetched(written.Where(IsPartOfDose)) : []));
        }

        foreach (var span in stored.Spans)
        {
            var table = StateSpanTables.Single(t => t.Category == span.Category);
            treatments.Add(table.Project(StateSpanMapper.ToEntity(span), CarbFoodIndex.Empty));
        }

        return treatments;
    }

    /// <summary>
    /// The dose of <paramref name="correlated"/> that <paramref name="part"/> is served with, or none: one
    /// uploaded in the same treatment, else the main dose of its correlation, a bolus before a carb intake.
    /// </summary>
    internal static IV4Record? DoseOf(IV4Record part, IEnumerable<IV4Record> correlated)
    {
        if (part.CorrelationId is not { } correlationId)
            return null;

        var doses = correlated.Where(d => d is Bolus or CarbIntake && d.CorrelationId == correlationId).ToList();
        return MainOf(doses.Where(dose => IsSameUpload(part, dose))) ?? MainOf(doses);

        static IV4Record? MainOf(IEnumerable<IV4Record> doses) =>
            (IV4Record?)MealHalf(doses.OfType<Bolus>()) ?? MealHalf(doses.OfType<CarbIntake>());
    }

    private static bool IsSameUpload(IV4Record part, IV4Record dose) =>
        part.LegacyId is { Length: > 0 } id && dose.LegacyId == id;

    /// <summary>The calculation and the extended part served with each dose, and the ids of all its parts, by the id of the dose.</summary>
    private sealed record DoseParts(
        IReadOnlyDictionary<Guid, BolusCalculation> Calculations, IReadOnlyDictionary<Guid, TempBasal> Extended, ILookup<Guid, Guid> Ids);

    /// <summary>
    /// The parts served with each dose of <paramref name="rows"/>, a deleted one with a deleted dose. A dose of
    /// several of a kind serves the first, by id: a treatment has the fields of one.
    /// </summary>
    private static DoseParts ByDose(IReadOnlyList<FetchedRecord> rows, IReadOnlyCollection<FetchedRecord> parts)
    {
        if (parts.Count == 0)
            return new DoseParts(new Dictionary<Guid, BolusCalculation>(), new Dictionary<Guid, TempBasal>(), Array.Empty<Guid>().ToLookup(id => id));

        var doses = rows.Where(r => r.Record is Bolus or CarbIntake)
            .ToLookup(r => (((IV4Record)r.Record).CorrelationId, r.Deleted), r => (IV4Record)r.Record);
        var joined = parts
            .Select(p => (Record: (IV4Record)p.Record, p.Deleted))
            .OrderBy(p => p.Record.Id)
            .Select(p => (p.Record, Dose: DoseOf(p.Record, doses[(p.Record.CorrelationId, p.Deleted)])))
            .Where(p => p.Dose is not null)
            .ToLookup(p => p.Dose!.Id, p => p.Record);
        return new DoseParts(
            FirstOfEach<BolusCalculation>(), FirstOfEach<TempBasal>(),
            joined.SelectMany(dose => dose.Select(part => (Dose: dose.Key, part.Id))).ToLookup(part => part.Dose, part => part.Id));

        Dictionary<Guid, TPart> FirstOfEach<TPart>() where TPart : class, IV4Record => joined
            .Where(dose => dose.OfType<TPart>().Any())
            .ToDictionary(dose => dose.Key, dose => dose.OfType<TPart>().First());
    }

    /// <summary>
    /// Serves on <paramref name="treatment"/>, projected from <paramref name="dose"/>, the parts <paramref name="joined"/>
    /// to it. A dose added to an extended bolus since is of another type, and a client that sends it back as that type
    /// would take the extended part away (<see cref="ExtendedBolusPart.Of"/>).
    /// </summary>
    private static void WithParts(Treatment treatment, IV4Record dose, DoseParts joined)
    {
        WithCalculation(treatment, dose, joined.Calculations);
        treatment.DosePartIds = [.. joined.Ids[dose.Id]];
        if (!joined.Extended.TryGetValue(dose.Id, out var extended))
            return;
        ExtendedBolusPart.Restore(treatment, extended);
        treatment.JoinsRecords |= dose.LegacyId is null || dose.LegacyId != extended.LegacyId;
        if (!ExtendedBolusPart.IsComboBolus(treatment.EventType))
            treatment.EventType = TreatmentTypes.ComboBolus;
    }

    /// <summary>
    /// Serves on <paramref name="treatment"/>, projected from <paramref name="dose"/>, the calculation made for it, and the
    /// event type of an uploaded one (<see cref="TreatmentUploadedEventType.For(BolusCalculation, Bolus?)"/>).
    /// </summary>
    private static void WithCalculation(
        Treatment treatment, IV4Record dose, IReadOnlyDictionary<Guid, BolusCalculation> calculated)
    {
        if (!calculated.TryGetValue(dose.Id, out var calculation))
            return;

        if (TreatmentUploadedEventType.For(calculation, dose as Bolus) is { } uploaded)
            treatment.EventType = uploaded;
        UploadedBolusCalc.Restore(treatment, calculation.AdditionalProperties);
        UploadedRest.RestoreAnnouncement(treatment, calculation.AdditionalProperties);
        ServeCalculation(treatment, calculation);
    }

    /// <summary>A copy of <paramref name="treatment"/> with no carbs in it.</summary>
    internal static Treatment WithoutCarbs(Treatment treatment)
    {
        var left = treatment.ShallowCopy();
        left.CarbsRecordId = null;
        left.CarbsSentApart = null;
        left.Carbs = left.Fat = left.Protein = null;
        left.AbsorptionTime = left.CarbTime = null;
        left.FoodType = null;
        return left;
    }

    /// <summary>The live <paramref name="records"/> as a read of their tables fetches them.</summary>
    internal static List<FetchedRecord> Fetched(IEnumerable<IV4Record> records) =>
    [
        .. records.Select(record => new FetchedRecord(
            ByServedPrecedence.First(table => table.Model == record.GetType()),
            record, record.Id, record.CreatedAt, record.ModifiedAt)),
    ];

    /// <remarks>A deleted treatment is served with the text of its deleted Note when no live Note holds one.</remarks>
    private static Treatment WithNotes(
        Treatment treatment,
        string? key,
        bool deleted,
        IReadOnlyDictionary<string, NoteBeside>? notes,
        IReadOnlyDictionary<string, NoteBeside>? deletedNotes)
    {
        if (key is null)
            return treatment;

        var note = notes?.GetValueOrDefault(key);
        if (note is null && deleted)
            note = deletedNotes?.GetValueOrDefault(key);
        note?.ServeOn(treatment);
        return treatment;
    }

    /// <summary>
    /// The treatment id a served record other than a Note was written under, which the Note its
    /// treatment wrote beside it carries; see <see cref="NotesServedWithAnotherRecord"/>.
    /// </summary>
    internal static string? ServedKey(object record) => record switch
    {
        StateSpanEntity span => span.LegacyId,
        Note => null,
        IV4Record v4 => v4.LegacyId,
        _ => null,
    };

    /// <summary>
    /// Pairs boluses and carb intakes by CorrelationId. Under N:M a single correlation may have
    /// multiple boluses and/or multiple carb intakes: the dominant-dose bolus + carb are projected
    /// as the primary Meal Bolus and returned as consumed, and any extras flow through as separate
    /// Correction Bolus / Carb Correction treatments. Ordering by descending Insulin/Carbs picks the
    /// record a human would recognise as the main one; ThenBy(Id) is a deterministic tiebreaker so
    /// same-timestamp, same-dose records don't produce non-deterministic output across requests.
    /// A deleted and a live record never pair: the meal a client knows is deleted only when both
    /// constituents are.
    /// </summary>
    private static HashSet<object> PairMeals(
        IReadOnlyList<FetchedRecord> records,
        CarbFoodIndex foods,
        IReadOnlyDictionary<string, NoteBeside>? notes,
        IReadOnlyDictionary<string, NoteBeside>? deletedNotes,
        DoseParts joined,
        List<Treatment> treatments
    )
    {
        var paired = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var (bolus, carb, deleted) in MealsOf(records))
        {
            paired.Add(bolus.Record);
            paired.Add(carb.Record);

            var meal = ProjectMealBolus(bolus.Record, carb.Record, foods.For(carb.Record.Id));
            UploadedBolusCalc.Restore(meal, carb.Record.AdditionalProperties);
            UploadedBolusCalc.Restore(meal, bolus.Record.AdditionalProperties);
            WithParts(meal, carb.Record, joined);
            WithParts(meal, bolus.Record, joined);

            // The meal carries the newer of the two stamps: stamping the older one leaves the other
            // record above the cursor the consumer derives from this page, which re-serves the same
            // meal on the next request without ever advancing.
            treatments.Add(Stamp(
                WithNotes(
                    meal,
                    bolus.Record.LegacyId ?? carb.Record.LegacyId,
                    deleted,
                    notes,
                    deletedNotes),
                TimeBounds.Earlier(bolus.Record.CreatedAt, carb.Record.CreatedAt),
                TimeBounds.Later(bolus.Modified, carb.Modified),
                deleted));
        }

        return paired;
    }

    /// <summary>The bolus and the carb intake of <paramref name="records"/> served as each Meal Bolus.</summary>
    internal static IEnumerable<((Bolus Record, DateTime Modified) Bolus, (CarbIntake Record, DateTime Modified) Carbs, bool Deleted)> MealsOf(
        IReadOnlyList<FetchedRecord> records)
    {
        var boluses = Correlated<Bolus>(records);
        var carbs = Correlated<CarbIntake>(records);
        foreach (var key in boluses.Select(g => g.Key).Union(carbs.Select(g => g.Key)))
        {
            if (MealHalf(boluses[key].Select(b => b.Record)) is not { } mealBolus
                || MealHalf(carbs[key].Select(c => c.Record)) is not { } mealCarbs)
                continue;

            yield return (
                boluses[key].First(b => ReferenceEquals(b.Record, mealBolus)),
                carbs[key].First(c => ReferenceEquals(c.Record, mealCarbs)),
                key.Deleted);
        }
    }

    /// <summary>
    /// The bolus or carb intake of one correlation that <see cref="PairMeals"/> serves as half of its
    /// Meal Bolus: the largest dose, the lowest id on a tie.
    /// </summary>
    internal static T? MealHalf<T>(IEnumerable<T> correlated) where T : class, IV4Record =>
        correlated
            .OrderByDescending(record => record switch
            {
                Bolus bolus => bolus.Insulin,
                CarbIntake carb => carb.Carbs,
                _ => 0,
            })
            .ThenBy(record => record.Id)
            .FirstOrDefault();

    private static ILookup<(Guid CorrelationId, bool Deleted), (T Record, DateTime Modified)> Correlated<T>(
        IReadOnlyList<FetchedRecord> records
    )
        where T : class, IV4Record =>
        records
            .Select(r => (Record: r.Record as T, r.Modified, r.Deleted))
            .Where(r => r.Record?.CorrelationId is not null)
            .ToLookup(r => (r.Record!.CorrelationId!.Value, r.Deleted), r => (r.Record!, r.Modified));

    private static Treatment Stamp(Treatment treatment, DateTime createdAt, DateTime modifiedAt, bool deleted)
    {
        treatment.SrvCreated = createdAt.ToMills();
        treatment.SrvModified = modifiedAt.ToMills();
        if (deleted)
            treatment.IsValid = false;
        return treatment;
    }

    private static Treatment ProjectMealBolus(Bolus bolus, CarbIntake carb, List<TreatmentFood> foods)
    {
        var treatment = new Treatment
        {
            Id = bolus.Id.ToString(),
            LegacyId = bolus.LegacyId,
            RecordId = bolus.Id,
            CarbsRecordId = carb.Id,
            AdditionalProperties = TreatmentClientId.ToTreatment(bolus.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(bolus.AdditionalProperties),
            EventType = TreatmentUploadedEventType.For(bolus, bolus.AdditionalProperties)
                ?? TreatmentUploadedEventType.For(bolus, carb.AdditionalProperties)
                ?? TreatmentTypes.MealBolus,
            Mills = bolus.Mills,
            Insulin = bolus.Insulin,
            Programmed = bolus.Programmed,
            Unabsorbed = bolus.Unabsorbed,
            PreBolus = TreatmentUploadedPreBolus.Of(bolus.AdditionalProperties),
            Carbs = carb.Carbs,
            FoodType = TreatmentFood.DeriveFoodType(foods),
            Fat = DeriveTotalFat(foods) ?? carb.FatGrams,
            Protein = DeriveTotalProtein(foods) ?? carb.ProteinGrams,
            AbsorptionTime = carb.AbsorptionTime,
            CarbTime = carb.CarbTime.HasValue ? (int?)((int)carb.CarbTime.Value) : null,
            DataSource = bolus.DataSource,
            SyncIdentifier = bolus.SyncIdentifier,
            InsulinType = bolus.InsulinType,
            UtcOffset = bolus.UtcOffset,
            Automatic = bolus.Automatic,
            CarbsSentApart = string.IsNullOrEmpty(bolus.LegacyId) || carb.LegacyId != bolus.LegacyId ? carb : null,
        };
        RestoreBolus(treatment, bolus);
        UploadedRest.RestoreCarbs(treatment, carb);
        treatment.JoinsRecords = bolus.LegacyId is null || bolus.LegacyId != carb.LegacyId
            || V4TreatmentChanges.IsOfAConnector(bolus.DataSource) || V4TreatmentChanges.IsOfAConnector(carb.DataSource);
        return treatment;
    }

    private static Treatment ProjectCorrectionBolus(Bolus bolus)
    {
        var treatment = new Treatment
        {
            Id = bolus.Id.ToString(),
            LegacyId = bolus.LegacyId,
            RecordId = bolus.Id,
            AdditionalProperties = TreatmentClientId.ToTreatment(bolus.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(bolus.AdditionalProperties),
            EventType = TreatmentUploadedEventType.For(bolus, bolus.AdditionalProperties) ?? TreatmentTypes.CorrectionBolus,
            Mills = bolus.Mills,
            Insulin = bolus.Insulin,
            Programmed = bolus.Programmed,
            Unabsorbed = bolus.Unabsorbed,
            PreBolus = TreatmentUploadedPreBolus.Of(bolus.AdditionalProperties),
            DataSource = bolus.DataSource,
            SyncIdentifier = bolus.SyncIdentifier,
            InsulinType = bolus.InsulinType,
            UtcOffset = bolus.UtcOffset,
            // Preserve the algorithm/manual distinction (SMBs, auto-boluses): the v4 Bolus.Automatic
            // flag (set alongside Kind=Algorithm during decomposition) maps onto the legacy Nightscout
            // `automatic` field so v1/v3 clients (LoopFollow, Trio import) can tell an SMB from a
            // user-initiated bolus.
            Automatic = bolus.Automatic,
        };
        RestoreBolus(treatment, bolus);
        return treatment;
    }

    private static void RestoreBolus(Treatment treatment, Bolus bolus)
    {
        BolusUploadedFields.Restore(treatment, bolus);
        if (UploadedAppFields.IsAaps(bolus.App, bolus.Device))
            AapsInsulin.Serve(treatment, bolus.InsulinContext);
    }

    private static Treatment ProjectCarbCorrection(CarbIntake carb, List<TreatmentFood> foods)
    {
        var treatment = new Treatment
        {
            Id = carb.Id.ToString(),
            LegacyId = carb.LegacyId,
            RecordId = carb.Id,
            PreBolusMealId = PreBolusSplit.MealIdOf(carb.AdditionalProperties),
            AdditionalProperties = TreatmentClientId.ToTreatment(carb.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(carb.AdditionalProperties),
            EventType = TreatmentUploadedEventType.Of(carb.AdditionalProperties) ?? TreatmentTypes.CarbCorrection,
            Mills = carb.Mills,
            Carbs = carb.Carbs,
            FoodType = TreatmentFood.DeriveFoodType(foods),
            Fat = DeriveTotalFat(foods) ?? carb.FatGrams,
            Protein = DeriveTotalProtein(foods) ?? carb.ProteinGrams,
            AbsorptionTime = carb.AbsorptionTime,
            CarbTime = carb.CarbTime.HasValue ? (int?)((int)carb.CarbTime.Value) : null,
            DataSource = carb.DataSource,
            SyncIdentifier = carb.SyncIdentifier,
            UtcOffset = carb.UtcOffset,
        };
        UploadedAppFields.RestoreAll(treatment, carb.AdditionalProperties, carb.App, carb.Device);
        UploadedPumpFields.RestoreWithPumpId(treatment, carb.AdditionalProperties);
        UploadedLength.RestoreOfCarbs(treatment, carb.AdditionalProperties);
        UploadedRest.Restore(treatment, carb.AdditionalProperties);
        return treatment;
    }

    internal static double? DeriveTotalFat(List<TreatmentFood> foods)
    {
        var sum = foods
            .Where(f => f.FatPerPortion.HasValue && f.Portions > 0)
            .Sum(f => (double)(f.FatPerPortion!.Value * f.Portions));
        return sum > 0 ? sum : null;
    }

    internal static double? DeriveTotalProtein(List<TreatmentFood> foods)
    {
        var sum = foods
            .Where(f => f.ProteinPerPortion.HasValue && f.Portions > 0)
            .Sum(f => (double)(f.ProteinPerPortion!.Value * f.Portions));
        return sum > 0 ? sum : null;
    }

    private static Treatment ProjectBgCheck(BGCheck bgCheck)
    {
        var treatment = new Treatment
        {
            Id = bgCheck.Id.ToString(),
            LegacyId = bgCheck.LegacyId,
            RecordId = bgCheck.Id,
            AdditionalProperties = TreatmentClientId.ToTreatment(bgCheck.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(bgCheck.AdditionalProperties),
            EventType = TreatmentTypes.BgCheck,
            Mills = bgCheck.Mills,
            Glucose = bgCheck.Glucose,
            Mgdl = bgCheck.Mgdl,
            Mmol = bgCheck.Mmol,
            GlucoseType = bgCheck.GlucoseType?.ToString(),
            Units = UploadedGlucoseUnits.Of(bgCheck),
            DataSource = bgCheck.DataSource,
            SyncIdentifier = bgCheck.SyncIdentifier,
            UtcOffset = bgCheck.UtcOffset,
        };
        UploadedAppFields.RestoreAll(treatment, bgCheck.AdditionalProperties, bgCheck.App, bgCheck.Device);
        UploadedPumpFields.RestoreWithPumpId(treatment, bgCheck.AdditionalProperties);
        UploadedRest.Restore(treatment, bgCheck.AdditionalProperties);
        return treatment;
    }

    private static Treatment ProjectNote(Note note)
    {
        var duration = KeptField.Double(note.AdditionalProperties, StateSpanMetadataExtensions.UploadedDurationKey);
        var treatment = new Treatment
        {
            Id = note.Id.ToString(),
            LegacyId = note.LegacyId,
            RecordId = note.Id,
            AdditionalProperties = TreatmentClientId.ToTreatment(note.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(note.AdditionalProperties),
            EventType = note.EventType ?? TreatmentTypes.Note,
            Mills = note.Mills,
            Notes = note.Text,
            IsAnnouncement = note.IsAnnouncement,
            Duration = duration,
            DurationIsUploaded = duration is not null,
            DurationIsNotKept = duration is null,
            DataSource = note.DataSource,
            SyncIdentifier = note.SyncIdentifier,
            UtcOffset = note.UtcOffset,
        };
        UploadedAppFields.RestoreAll(treatment, note.AdditionalProperties, note.App, note.Device);
        UploadedPumpFields.RestoreWithPumpId(treatment, note.AdditionalProperties);
        UploadedRest.Restore(treatment, note.AdditionalProperties);
        return treatment;
    }

    internal static Treatment ProjectDeviceEvent(DeviceEvent deviceEvent)
    {
        TreatmentTypeMaps.DeviceEventTypeNames.TryGetValue(deviceEvent.EventType, out var eventTypeString);
        var treatment = new Treatment
        {
            Id = deviceEvent.Id.ToString(),
            LegacyId = deviceEvent.LegacyId,
            RecordId = deviceEvent.Id,
            AdditionalProperties = TreatmentClientId.ToTreatment(deviceEvent.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(deviceEvent.AdditionalProperties),
            EventType = eventTypeString ?? deviceEvent.StoredEventType ?? deviceEvent.EventType.ToString(),
            Mills = deviceEvent.Mills,
            Notes = deviceEvent.Notes,
            DataSource = deviceEvent.DataSource,
            SyncIdentifier = deviceEvent.SyncIdentifier,
            UtcOffset = deviceEvent.UtcOffset,
        };
        UploadedAppFields.RestoreAll(treatment, deviceEvent.AdditionalProperties, deviceEvent.App, deviceEvent.Device);
        UploadedPumpFields.RestoreWithPumpId(treatment, deviceEvent.AdditionalProperties);
        UploadedRest.Restore(treatment, deviceEvent.AdditionalProperties);
        return treatment;
    }

    internal static Treatment ProjectBolusCalculation(BolusCalculation bc)
    {
        var treatment = new Treatment
        {
            Id = bc.Id.ToString(),
            LegacyId = bc.LegacyId,
            RecordId = bc.Id,
            AdditionalProperties = TreatmentClientId.ToTreatment(bc.AdditionalProperties),
            RawTimestamp = TreatmentUploadedTimestamp.Of(bc.AdditionalProperties),
            EventType = TreatmentTypes.BolusWizard,
            Mills = bc.Mills,
            Carbs = bc.CarbInput,
            DataSource = bc.DataSource,
            UtcOffset = bc.UtcOffset,
        };
        UploadedAppFields.RestoreAll(treatment, bc.AdditionalProperties, bc.App, bc.Device);
        UploadedPumpFields.RestoreWithPumpId(treatment, bc.AdditionalProperties);
        UploadedSyncIdentifier.Restore(treatment, bc.AdditionalProperties);
        ServeCalculation(treatment, bc);
        UploadedRest.Restore(treatment, bc.AdditionalProperties);
        return treatment;
    }

    /// <summary>The fields only a calculation holds. <see cref="BolusCalculation.CarbInput"/> is not one: a dose serves its own carbs.</summary>
    private static void ServeCalculation(Treatment treatment, BolusCalculation bc)
    {
        treatment.BloodGlucoseInput = bc.BloodGlucoseInput;
        treatment.BloodGlucoseInputSource = bc.BloodGlucoseInputSource;
        treatment.InsulinOnBoard = bc.InsulinOnBoard;
        treatment.InsulinRecommendationForCorrection = bc.InsulinRecommendationForCorrection;
        treatment.CR = bc.CarbRatio;
        treatment.CalculationType = bc.CalculationType.HasValue
            ? (Nocturne.Core.Models.CalculationType)(int)bc.CalculationType.Value
            : null;
        treatment.InsulinRecommendationForCarbs = bc.InsulinRecommendationForCarbs;
        treatment.InsulinProgrammed = bc.InsulinProgrammed;
        treatment.EnteredInsulin = bc.EnteredInsulin ?? treatment.EnteredInsulin;
        treatment.SplitNow = bc.SplitNow ?? treatment.SplitNow;
        treatment.SplitExt = bc.SplitExt ?? treatment.SplitExt;
        treatment.PreBolus ??= bc.PreBolus;
    }
}

/// <summary>What the Note a treatment wrote beside the record it is served as gives that treatment.</summary>
internal sealed record NoteBeside(string Text, bool IsAnnouncement)
{
    public static NoteBeside Of(Note note) => new(note.Text, note.IsAnnouncement);

    public void ServeOn(Treatment treatment)
    {
        treatment.Notes = Text;
        if (IsAnnouncement)
            treatment.IsAnnouncement = true;
    }
}
