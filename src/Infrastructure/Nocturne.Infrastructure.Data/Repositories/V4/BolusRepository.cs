using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing bolus records. A deduplication participant on top of the sync-key
/// upsert and keyed delete of <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/>, so it keeps only
/// the <c>GetAsync</c> overload that adds a bolus kind and a keyset cursor to the base read.
/// </summary>
public class BolusRepository : SyncUpsertRepositoryBase<Bolus, BolusEntity>, IBolusRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BolusRepository"/> class.
    /// </summary>
    public BolusRepository(
        INocturneDbContextFactory contextFactory,
        IDuplicateLinker linker,
        IAuditContext auditContext,
        ILogger<BolusRepository> logger,
        IRecordChangePublisher? changes = null)
        : base(contextFactory, auditContext, logger, changes, linker: linker)
    {
    }

    /// <inheritdoc />
    protected override BolusEntity ToEntity(Bolus model) => BolusMapper.ToEntity(model);

    /// <inheritdoc cref="DecomposedTreatmentTables.IsStoredRecord"/>
    protected override bool UpdatesStored(BolusEntity stored, Bolus record) =>
        DecomposedTreatmentTables.IsStoredRecord(stored, () => ToEntity(record));

    /// <inheritdoc />
    protected override Bolus ToDomain(BolusEntity entity) => BolusMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(BolusEntity target, Bolus source) => BolusMapper.UpdateEntity(target, source);

    /// <summary>
    /// The boluses of a source that repeats doses that were written after they were last judged: their time and amount
    /// say whether two of them are one dose. The link's stamp says when that was, so one whose judging failed is judged
    /// when the source sends it next. A link that is gone, as one is after a day alone in its group, says nothing, so a row
    /// written again since it was stored is judged and linked.
    /// </summary>
    protected override async Task<IReadOnlyList<BolusEntity>> JudgedAgainAsync(
        NocturneDbContext ctx, IReadOnlyList<BolusEntity> read, IReadOnlyList<BolusEntity> changed, CancellationToken ct)
    {
        var repeatable = read
            .Where(e => MatchCriteriaMapper.From(e) is { RepeatableAt: not null, RepeatableChanged: false })
            .ToList();
        if (repeatable.Count == 0)
            return [];

        var judged = await LinkedRecordTypes.LinkedAtAsync(ctx, RecordType.Bolus, [.. repeatable.Select(e => e.Id)], ct);
        return
        [
            .. repeatable.Where(e => judged.TryGetValue(e.Id, out var at)
                ? at < e.SysUpdatedAt
                : changed.Contains(e) || e.SysUpdatedAt - e.SysCreatedAt > TimeSpan.FromMinutes(1)),
        ];
    }

    /// <remarks>
    /// A new record that repeats a dose a person deleted is left out as that dose is, unless another copy of it is live:
    /// then they deleted a copy, and the new one joins what is left.
    /// </remarks>
    protected override async Task<UpsertSplit> SplitUpsertsAsync(
        NocturneDbContext ctx, List<BolusEntity> entities, IReadOnlySet<Guid> matchedByLegacyId, CancellationToken ct)
    {
        var split = await base.SplitUpsertsAsync(ctx, entities, matchedByLegacyId, ct);
        var repeatable = split.ToInsert.Where(e => MatchCriteriaMapper.RepeatsDoses(e.DataSource)).ToList();
        if (repeatable.Count == 0)
            return split;

        var sources = repeatable.Select(e => e.DataSource).Distinct().ToArray();
        var times = repeatable.Select(e => RecordTime.AtMillisecond(e.Timestamp)).Distinct().ToArray();
        var deleted = await ctx.UserTombstones<BolusEntity>()
            .Where(e => sources.Contains(e.DataSource) && times.Contains(e.Timestamp))
            .Select(e => e.Id)
            .ToListAsync(ct);
        if (deleted.Count == 0)
            return split;

        var live = await ctx.Boluses.AsNoTracking()
            .Where(e => sources.Contains(e.DataSource) && times.Contains(e.Timestamp))
            .Select(e => e.Id)
            .ToListAsync(ct);
        var info = await LinkedRecordTypes.LoadRecordInfoAsync(ctx, RecordType.Bolus, [.. deleted, .. live], ct);
        await LinkedRecordTypes.MarkPersonActsAsync(ctx, RecordType.Bolus, info, ct);
        var refused = repeatable
            .Where(e => MatchCriteriaMapper.From(e) is var given
                && deleted.Exists(id => DuplicateMatching.IsRepeat(info[id].Given, given))
                && !live.Exists(id => DuplicateMatching.IsRepeat(info[id].Given, given)))
            .ToHashSet();
        return split with
        {
            ToInsert = [.. split.ToInsert.Where(e => !refused.Contains(e))],
            SkippedDeleted = split.SkippedDeleted + refused.Count,
        };
    }

    /// <inheritdoc />
    protected override bool HoldsAmount(BolusEntity row, double amount) => row.Insulin == amount;

    /// <inheritdoc />
    protected override async Task<int> SaveWriteAsync(
        NocturneDbContext ctx, BolusEntity written, DateTime? vacatedAt, List<Guid> promoted, CancellationToken ct)
    {
        await JoinCalculationsAsync(ctx, [written], ct);
        return await base.SaveWriteAsync(ctx, written, vacatedAt, promoted, ct);
    }

    /// <inheritdoc />
    protected override async Task OnBulkSavedAsync(
        NocturneDbContext ctx, IReadOnlyList<BolusEntity> written, IReadOnlyList<DateTime> vacatedAt,
        List<Guid> promoted, CancellationToken ct)
    {
        if (await JoinCalculationsAsync(ctx, written, ct))
            await ctx.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Puts each calculation that one of <paramref name="written"/> names, and that is in no group, in the group of that
    /// bolus. v1 and v3 serve a calculation with the dose of its group, and a client that stores one through V4 names no
    /// group for it: served apart, its carbs would count again beside those of the meal.
    /// </summary>
    /// <returns>Whether any was, for the caller to save.</returns>
    private static async Task<bool> JoinCalculationsAsync(
        NocturneDbContext ctx, IReadOnlyList<BolusEntity> written, CancellationToken ct)
    {
        var groups = written.Where(b => b is { BolusCalculationId: not null, CorrelationId: not null })
            .DistinctBy(b => b.BolusCalculationId)
            .ToDictionary(b => b.BolusCalculationId!.Value, b => b.CorrelationId);
        if (groups.Count == 0)
            return false;

        Guid[] ids = [.. groups.Keys];
        await ctx.BolusCalculations.Where(c => ids.Contains(c.Id) && c.CorrelationId == null)
            .ForEachAsync(c => c.CorrelationId = groups[c.Id], ct);
        return ctx.ChangeTracker.Entries<BolusCalculationEntity>().Any(e => e.State == EntityState.Modified);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteUnchangedAsync(
        string dataSource, Bolus row, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var (id, insulin, wasEdited) = (row.Id, row.Insulin, row.EditedFields is { Length: > 0 });
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx, ctx.Boluses.Where(e => e.Id == id && e.DataSource == dataSource && e.Insulin == insulin && (wasEdited || e.EditedFields == null)),
            $"data_source={dataSource};id={id}", DuplicateDelete.PromoteSurvivor, origin, ct) > 0;
    }

    /// <summary>
    /// Gets bolus records based on filter criteria.
    /// Hides the non-primary copies of duplicate groups.
    /// </summary>
    /// <param name="from">Optional start timestamp filter.</param>
    /// <param name="to">Optional end timestamp filter.</param>
    /// <param name="device">Optional device filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">The maximum number of records to return.</param>
    /// <param name="offset">The number of records to skip.</param>
    /// <param name="descending">Whether to sort by timestamp in descending order.</param>
    /// <param name="kind">Optional bolus kind filter.</param>
    /// <param name="afterTimestamp">Keyset cursor timestamp. When paired with <paramref name="afterId"/>, replaces offset-based pagination.</param>
    /// <param name="afterId">Keyset cursor record ID (tiebreaker). When paired with <paramref name="afterTimestamp"/>, replaces offset-based pagination.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of bolus records.</returns>
    public async Task<IEnumerable<Bolus>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        BolusKind? kind = null,
        DateTime? afterTimestamp = null,
        Guid? afterId = null,
        CancellationToken ct = default
    )
    {
        if (afterTimestamp is null || afterId is null)
        {
            var page = await PageAsync(
                kind is null ? "all" : $"kind {kind}", from, to, device, source, limit, offset, descending, ct, OfKind);
            return page.Select(BolusMapper.ToDomainModel);
        }

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await PagedRead(
            ctx.Boluses.AsNoTracking(), from, to, device, source, limit, offset, descending,
            OfKind, afterTimestamp, afterId).ToListAsync(ct);
        return entities.Select(BolusMapper.ToDomainModel);

        IQueryable<BolusEntity> OfKind(IQueryable<BolusEntity> query) =>
            kind.HasValue ? query.Where(e => e.BolusKind == kind.Value.ToString()) : query;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<DateTime>> GetAlgorithmTimesAsync(
        DateTime from, DateTime to, IReadOnlyCollection<string>? dataSources, CancellationToken ct = default)
    {
        if (dataSources is null && HistoryReadWindow.Current is not null)
        {
            return (await GetAsync(
                from, to, device: null, source: null, int.MaxValue, offset: 0, descending: false, BolusKind.Algorithm, ct: ct))
                .Select(b => b.Timestamp);
        }

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var algorithm = BolusKind.Algorithm.ToString();
        return await PagedRead(
                ctx.Boluses.AsNoTracking(), from, to, device: null, source: null, int.MaxValue, offset: 0, descending: false,
                query => OfSources(query.Where(e => e.BolusKind == algorithm), dataSources))
            .Select(e => e.Timestamp)
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Bolus>> GetExtendedRunningAtAsync(DateTime at, CancellationToken ct = default) =>
        (await GetExtendedStartedWithinAsync(at - Bolus.MaxExtendedDuration, at, ct))
        .Where(b => b.Timestamp < at && (at - b.Timestamp).TotalMinutes < b.Duration);

    /// <inheritdoc />
    public async Task<IEnumerable<Bolus>> GetExtendedStartedWithinAsync(DateTime from, DateTime to, CancellationToken ct = default)
    {
        string?[] extended = [nameof(Core.Models.V4.BolusType.Square), nameof(Core.Models.V4.BolusType.Dual)];
        var entities = await PageAsync(
            "extended", from, to, device: null, source: null, int.MaxValue, offset: 0, descending: false, ct,
            query => query.Where(e => extended.Contains(e.BolusType)));
        return entities.Select(BolusMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Bolus>> GetUnattributedAsync(DateTime? from, DateTime? to, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.GetUnattributedAsync<BolusEntity>(from, to, limit, ct);
        return entities.Select(BolusMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    public async Task<int> SetPatientDeviceIdsAsync(IReadOnlyDictionary<Guid, Guid> patientDeviceIdByRecordId, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.SetPatientDeviceIdsAsync<BolusEntity>(patientDeviceIdByRecordId, ct);
    }

    /// <inheritdoc />
    public async Task<SyncKeyCorrelation?> GetCorrelationIdBySyncKeyAsync(
        string dataSource,
        string syncIdentifier,
        CancellationToken ct = default
    )
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var stored = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.Boluses.AsNoTracking()
                .Where(e => e.DataSource == dataSource && e.SyncIdentifier == syncIdentifier)
                .FirstOrDefaultAsync(token),
            ct);
        if (stored?.CorrelationId is not { } correlationId)
            return null;

        return new SyncKeyCorrelation(correlationId, (await HiddenAsync(ctx, [stored], ct)).Count > 0);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<StoredGroupBolus>> GetGroupBolusesAsync(
        IEnumerable<Guid> correlationIds, CancellationToken ct = default)
    {
        var ids = correlationIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.Boluses.AsNoTracking()
                .Where(e => e.CorrelationId != null && ids.Contains(e.CorrelationId.Value))
                .Select(e => new StoredGroupBolus(e.Id, e.CorrelationId!.Value, e.LegacyId, e.DataSource, e.WriterGrantId))
                .ToListAsync(token),
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="DecomposedTreatmentTables.All"/> deletes the boluses before the carbs, so carbs deleted with their bolus
    /// are deleted no earlier, and carbs the meal had lost before are.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, DeletedBolusGroup>> GetDeletedGroupsWithCarbsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var groups = new Dictionary<string, DeletedBolusGroup>(StringComparer.Ordinal);
        if (ids.Count == 0)
            return groups;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        foreach (var chunk in ids.Distinct(StringComparer.Ordinal).Chunk(LegacyWireIdLookups.IdsPerStatement))
        {
            var forms = LegacyIdCase.LookupForms(chunk);
            var ranges = chunk.Select(id => (Id: id, Range: OwnIdRange(id))).Where(r => r.Range is not null)
                .ToDictionary(r => r.Id, r => r.Range!.Value, StringComparer.Ordinal);
            // Repeated to a fixed number, so the statement has one shape with own ids and one without.
            var own = ranges.Values.ToList();
            if (own.Count > 0)
                own.AddRange(Enumerable.Repeat(own[^1], LegacyWireIdLookups.IdsPerStatement - own.Count));
            List<Expression<Func<BolusEntity, bool>>> matches = [e => e.LegacyId != null && forms.Contains(e.LegacyId)];
            foreach (var (low, high) in own)
                matches.Add(e => e.Id >= low && e.Id <= high);

            var deleted = await ctx.WriteWithHistoryClampLiftedAsync(
                token => ctx.Boluses.IncludingDeleted().AsNoTracking()
                    .Where(e => e.DeletedAt != null && !EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty)
                        && e.CorrelationId != null && ctx.CarbIntakes.Any(c => c.CorrelationId == e.CorrelationId))
                    .Where(LegacyWireIdLookups.AnyOf(matches))
                    .OrderBy(e => e.DeletedAt)
                    .Select(e => new
                    {
                        e.Id,
                        e.LegacyId,
                        CorrelationId = e.CorrelationId!.Value,
                        e.Timestamp,
                        CarbsDeleted = ctx.CarbIntakes.IncludingDeleted().Any(c => c.CorrelationId == e.CorrelationId
                            && c.DeletedAt >= e.DeletedAt && !EF.Property<bool>(c, NocturneDbContext.DeletedByUserProperty)),
                    })
                    .ToListAsync(token),
                ct);
            foreach (var bolus in deleted)
            {
                foreach (var id in chunk)
                {
                    if (LegacyIdCase.Stored(id) == LegacyIdCase.Stored(bolus.LegacyId)
                        || (ranges.TryGetValue(id, out var range) && bolus.Id.CompareTo(range.Low) >= 0 && bolus.Id.CompareTo(range.High) <= 0))
                        groups[id] = new DeletedBolusGroup(bolus.CorrelationId, bolus.Timestamp, bolus.CarbsDeleted);
                }
            }
        }

        return groups;
    }

    /// <summary>The row ids <paramref name="id"/> names when it is one, or the prefix of one that reads serve.</summary>
    private static (Guid Low, Guid High)? OwnIdRange(string id) =>
        Guid.TryParse(id, out var own) ? (own, own)
        : MongoObjectId.IsGuidPrefixShaped(id) && MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high) ? (low, high)
        : null;
}
