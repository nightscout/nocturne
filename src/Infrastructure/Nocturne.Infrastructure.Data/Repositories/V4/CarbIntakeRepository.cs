using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing carbohydrate intake records in the database. A deduplication
/// participant on top of the sync-key upsert and keyed delete of
/// <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/>, so it keeps only the <c>GetAsync</c>
/// overload that adds a keyset cursor to the base read.
/// </summary>
public class CarbIntakeRepository : SyncUpsertRepositoryBase<CarbIntake, CarbIntakeEntity>, ICarbIntakeRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CarbIntakeRepository"/> class.
    /// </summary>
    public CarbIntakeRepository(
        INocturneDbContextFactory contextFactory,
        IDuplicateLinker linker,
        IAuditContext auditContext,
        ILogger<CarbIntakeRepository> logger,
        IRecordChangePublisher? changes = null)
        : base(contextFactory, auditContext, logger, changes, linker: linker)
    {
    }

    /// <inheritdoc />
    protected override CarbIntakeEntity ToEntity(CarbIntake model) => CarbIntakeMapper.ToEntity(model);

    /// <inheritdoc cref="DecomposedTreatmentTables.IsStoredRecord"/>
    protected override bool UpdatesStored(CarbIntakeEntity stored, CarbIntake record) =>
        DecomposedTreatmentTables.IsStoredRecord(stored, () => ToEntity(record));

    /// <inheritdoc />
    protected override CarbIntake ToDomain(CarbIntakeEntity entity) => CarbIntakeMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(CarbIntakeEntity target, CarbIntake source) => CarbIntakeMapper.UpdateEntity(target, source);

    /// <inheritdoc />
    public override async Task<IEnumerable<WireLegacyId>> ResolvePreBolusCarbsLegacyIdsAsync(
        IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await LegacyWireIdLookups.ResolvePreBolusCarbsLegacyIdsAsync(
            ctx.CarbIntakes.IncludingDeleted().AsNoTracking(), e => e.Timestamp >= from && e.Timestamp <= to, ids, ct);
    }

    /// <inheritdoc />
    protected override bool HoldsAmount(CarbIntakeEntity row, double amount) => row.Carbs == amount;

    /// <inheritdoc />
    public async Task NameCopiesAsync(IReadOnlyCollection<CarbIntake> records, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        await CopyNaming.NameAsync<CarbIntakeEntity, CarbIntake>(
            ctx, RecordType.CarbIntake, records,
            e => new HiddenCopy { Id = e.Id, DataSource = e.DataSource, App = e.App, Timestamp = e.Timestamp, Amount = e.Carbs },
            ct);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteUnchangedAsync(
        string dataSource, CarbIntake row, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var (id, carbs, wasEdited) = (row.Id, row.Carbs, row.EditedFields is { Length: > 0 });
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx,
            ctx.CarbIntakes.Where(e => e.Id == id && e.DataSource == dataSource && e.Carbs == carbs && (wasEdited || e.EditedFields == null)
                && !ctx.TreatmentFoods.Any(line => line.CarbIntakeId == e.Id)),
            $"data_source={dataSource};id={id}", DuplicateDelete.PromoteSurvivor, origin, ct) > 0;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A food line has the id of the food entry it was made from. An older one has an id of its own, and is known by the
    /// food and the carbs of an entry matched to the intake. Any other line, or one more than there are such entries, is
    /// food a person put there or that of another source.
    /// </remarks>
    protected override IQueryable<CarbIntakeEntity> WithoutAdditions(
        NocturneDbContext ctx, IQueryable<CarbIntakeEntity> rows, string dataSource) =>
        rows.Where(e =>
            !ctx.TreatmentFoods.Any(line => line.CarbIntakeId == e.Id
                && !ctx.ConnectorFoodEntries.Any(entry => entry.ConnectorSource == dataSource
                    && (entry.Id == line.Id
                        || (entry.MatchedCarbIntakeId == e.Id && entry.FoodId == line.FoodId
                            && !line.CarbsUnknown && entry.Carbs == line.Carbs))))
            && ctx.TreatmentFoods.Count(line => line.CarbIntakeId == e.Id)
                <= ctx.ConnectorFoodEntries.Count(entry => entry.ConnectorSource == dataSource && entry.MatchedCarbIntakeId == e.Id));

    /// <inheritdoc />
    /// <remarks>
    /// Reads with the history clamp lifted, as <see cref="V4RepositoryBase{TModel,TEntity}.GetCorrelationIdsByLegacyIdAsync"/>
    /// does: a meal whose bolus the clamp hides keeps its carbs keyed apart from the bolus in the bolus's group.
    /// </remarks>
    public async Task<IEnumerable<StoredCarbIntake>> GetGroupCarbsAsync(
        IEnumerable<Guid> correlationIds, CancellationToken ct = default)
    {
        var ids = correlationIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.CarbIntakes.AsNoTracking()
                .Where(e => e.CorrelationId != null && ids.Contains(e.CorrelationId.Value))
                .ToListAsync(token),
            ct);
        var hidden = await HiddenAsync(ctx, rows, ct);
        return [.. rows.Select(e => new StoredCarbIntake(ToDomain(e), hidden.Contains(e), e.WriterGrantId, e.IsDuplicate))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeletedCarbs>> GetDeletedByPersonAsync(
        string source, DateTime from, DateTime to, TimeSpan sameMeal, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var tombstones = ctx.UserTombstones<CarbIntakeEntity>().Where(e => e.DataSource == source && e.LegacyId != null);
        tombstones = tombstones.Where(e => !ctx.CarbIntakes.Any(live => live.DeletedAt == null && live.LegacyId == e.LegacyId));
        // One that a person moved before they deleted it is not at the time the source gave.
        var rows = (await tombstones.Where(e => e.Timestamp >= from && e.Timestamp <= to).ToListAsync(ct))
            .Concat(await tombstones.Where(PersonEdits.IsMoved<CarbIntakeEntity>(true)).ToListAsync(ct))
            .DistinctBy(e => e.Id)
            .ToList();
        if (rows.Count == 0)
            return [];

        var info = await LinkedRecordTypes.LoadRecordInfoAsync(ctx, RecordType.CarbIntake, [.. rows.Select(e => e.Id)], ct);
        await LinkedRecordTypes.MarkPersonActsAsync(ctx, RecordType.CarbIntake, info, ct);

        var deleted = new List<(CarbIntake Given, DateTime DeletedAt)>();
        foreach (var row in rows.OrderByDescending(row => row.DeletedAt).DistinctBy(row => row.LegacyId))
        {
            if (info[row.Id].Given is not { RepeatableAt: { } at, RepeatableChanged: false, Carbs: { } carbs })
                continue;
            var given = CarbIntakeMapper.ToDomainModel(row);
            given.Timestamp = at.ToUtcDateTime();
            given.Carbs = carbs;
            if (given.Timestamp >= from && given.Timestamp <= to)
                deleted.Add((given, row.DeletedAt!.Value));
        }

        if (deleted.Count == 0)
            return [];

        var (first, last) = (deleted.Min(d => d.Given.Timestamp) - sameMeal, deleted.Max(d => d.Given.Timestamp) + sameMeal);
        var others = await ctx.CarbIntakes.IncludingDeleted().AsNoTracking()
            .Where(e => e.DataSource == source && e.Timestamp >= first && e.Timestamp <= last
                && (e.DeletedAt == null || !EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty)))
            .ToListAsync(ct);
        return
        [
            .. deleted.Select(d => new DeletedCarbs(d.Given,
            [
                .. others.Where(other => other.SysCreatedAt < d.DeletedAt && (other.DeletedAt is null || other.DeletedAt > d.DeletedAt)
                        && (other.Timestamp - d.Given.Timestamp).Duration() <= sameMeal)
                    .Select(CarbIntakeMapper.ToDomainModel),
            ])),
        ];
    }

    /// <inheritdoc />
    /// <remarks>
    /// Finds and saves the rows with the history clamp lifted, as an upsert matching a hidden row by its key
    /// does (<see cref="V4RepositoryBase{TModel,TEntity}.AsSent"/>). A hidden half is always answered as updated,
    /// since telling the writer a row it cannot read equals its upload would reveal the row.
    /// </remarks>
    public Task<BulkWrite<CarbIntake>> UpdateMealHalvesAsync(
        IReadOnlyList<(Guid Id, CarbIntake Sent)> halves, WriteOrigin origin, CancellationToken ct = default) =>
        AgainAfterAnEditAsync(() => UpdateStoredMealHalvesAsync(halves, origin, ct));

    private async Task<BulkWrite<CarbIntake>> UpdateStoredMealHalvesAsync(
        IReadOnlyList<(Guid Id, CarbIntake Sent)> halves, WriteOrigin origin, CancellationToken ct)
    {
        if (halves.Count == 0)
            return new BulkWrite<CarbIntake>([], 0);

        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var ids = halves.Select(h => h.Id).ToList();
        var stored = (await ctx.WriteWithHistoryClampLiftedAsync(
                token => ctx.CarbIntakes.Where(e => ids.Contains(e.Id)).ToListAsync(token), ct))
            .ToDictionary(e => e.Id);
        var hidden = await HiddenAsync(ctx, stored.Values, ct);

        List<CarbIntake> updated = [], unchanged = [], changed = [], vacated = [];
        foreach (var (id, sent) in halves)
        {
            if (!stored.TryGetValue(id, out var entity))
                continue;

            var before = ToDomain(entity);
            var (legacyId, correlationId) = (entity.LegacyId, entity.CorrelationId);
            WriteOnto(entity, () => entity.EditKeepingSyncKey(() => ApplyUpdate(entity, sent)));
            entity.LegacyId = string.IsNullOrEmpty(legacyId) ? sent.LegacyId : legacyId;
            entity.CorrelationId = correlationId;
            ctx.CutToStored(ctx.Entry(entity));
            var answer = hidden.Contains(entity) ? AsSent(ToEntity(sent), entity) : ToDomain(entity);
            (hidden.Contains(entity) || !NocturneDbContext.WritesNothing(ctx.Entry(entity)) ? updated : unchanged).Add(answer);
            if (!HasMaterialChange(ctx, entity))
                continue;
            changed.Add(answer);
            vacated.Add(before);
        }

        await ctx.WriteWithHistoryClampLiftedAsync(token => ctx.SaveChangesAsync(token), ct);
        if (changed.Count > 0)
            await RaiseBroadcastAsync([], changed, [], origin, ct, vacated: vacated, hidden: HiddenCopies(stored.Values));
        else if (updated.Count > 0)
            await ReportWrittenAsync();
        return new BulkWrite<CarbIntake>([.. updated, .. unchanged], 0) { Updated = updated, Unchanged = unchanged };
    }

    /// <summary>
    /// Gets carbohydrate intake records based on filter criteria.
    /// Hides the non-primary copies of duplicate groups.
    /// </summary>
    /// <param name="from">Optional start timestamp filter.</param>
    /// <param name="to">Optional end timestamp filter.</param>
    /// <param name="device">Optional device filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">The maximum number of records to return.</param>
    /// <param name="offset">The number of records to skip.</param>
    /// <param name="descending">Whether to sort by timestamp in descending order.</param>
    /// <param name="afterTimestamp">Keyset cursor timestamp. When paired with <paramref name="afterId"/>, replaces offset-based pagination.</param>
    /// <param name="afterId">Keyset cursor record ID (tiebreaker). When paired with <paramref name="afterTimestamp"/>, replaces offset-based pagination.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of carbohydrate intakes.</returns>
    public async Task<IEnumerable<CarbIntake>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        DateTime? afterTimestamp = null,
        Guid? afterId = null,
        CancellationToken ct = default
    )
    {
        if (afterTimestamp is null || afterId is null)
        {
            return (await PageAsync("all", from, to, device, source, limit, offset, descending, ct))
                .Select(CarbIntakeMapper.ToDomainModel);
        }

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await PagedRead(
            ctx.CarbIntakes.AsNoTracking(), from, to, device, source, limit, offset, descending,
            afterTimestamp: afterTimestamp, afterId: afterId).ToListAsync(ct);
        return entities.Select(CarbIntakeMapper.ToDomainModel);
    }

    public async Task<IReadOnlyList<CarbIntake>> GetMealCandidatesAsync(
        DateTime from,
        DateTime to,
        bool demo,
        CancellationToken ct = default
    )
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx
            .CarbIntakes.AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp <= to && e.Carbs > 0);

        query = demo
            ? query.Where(e => e.DataSource == DataSources.DemoService)
            : query.Where(e => e.DataSource != DataSources.DemoService);
        query = query.Where(e => e.SyncIdentifier == null || !e.SyncIdentifier.StartsWith(FoodLogCarbs.SyncIdentifierPrefix));

        var entities = await OncePerMealAsync(ctx, await query.OrderByDescending(e => e.Timestamp).ToListAsync(ct), ct);
        return entities.Select(CarbIntakeMapper.ToDomainModel).ToList();
    }

    /// <summary>
    /// A food log's intake kept from what loops read (<see cref="FoodLogCarbs.Held"/>): never served by v1 or v3,
    /// nor as the identity or a copy of a duplicate group they serve.
    /// </summary>
    public static readonly Expression<Func<CarbIntakeEntity, bool>> HeldFromLoops = e =>
        e.SyncIdentifier != null
        && e.SyncIdentifier.StartsWith(FoodLogCarbs.SyncIdentifierPrefix)
        && !e.SyncIdentifier.EndsWith(FoodLogCarbs.LiveSuffix);

    /// <summary>
    /// The rows of <see cref="GetServedToLoopsAsync"/>, for the legacy reads that do not go through it: every
    /// row but a held one, deleted or not. A held row is never served, not even as a duplicate group's identity
    /// (<see cref="HeldFromLoops"/>), so no client holds its id and its delete tells none of them anything, while
    /// a loop can match a carbs record it never had to one of its own by time. A served row keeps its
    /// <see cref="FoodLogCarbs.LiveSuffix"/> when deleted, so its tombstone passes.
    /// </summary>
    public static readonly Expression<Func<CarbIntakeEntity, bool>> ServedToLoops = e =>
        e.SyncIdentifier == null
        || !e.SyncIdentifier.StartsWith(FoodLogCarbs.SyncIdentifierPrefix)
        || e.SyncIdentifier.EndsWith(FoodLogCarbs.LiveSuffix);

    public async Task<IReadOnlyList<HistoryRecord<CarbIntake>>> GetServedToLoopsAsync(
        DateTime? from, DateTime? to, int limit, bool descending, bool includeDeleted, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = includeDeleted ? ctx.CarbIntakes.IncludingDeleted() : ctx.CarbIntakes;
        var entities = await PagedRead(
            rows.AsNoTracking(), from, to, device: null, source: null, limit, offset: 0, descending,
            extra: query => query.Where(ServedToLoops)).ToListAsync(ct);
        return entities.Select(e => new HistoryRecord<CarbIntake>(CarbIntakeMapper.ToDomainModel(e), e.DeletedAt is not null)).ToList();
    }

    public Task<IReadOnlyList<CarbIntake>> GetWrittenByAsync(
        string dataSource, string syncIdentifierPrefix, int limit, CancellationToken ct = default) =>
        GetWrittenByAsync(dataSource, syncIdentifierPrefix, "", limit, ct);

    public async Task<IReadOnlyList<CarbIntake>> GetWrittenByAsync(
        string dataSource, string syncIdentifierPrefix, string syncIdentifierSuffix, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = ctx.CarbIntakes.AsNoTracking()
            .Where(e => e.DataSource == dataSource && e.SyncIdentifier != null && e.SyncIdentifier.StartsWith(syncIdentifierPrefix));
        if (syncIdentifierSuffix.Length > 0)
            rows = rows.Where(e => e.SyncIdentifier!.EndsWith(syncIdentifierSuffix));
        var entities = await rows
            .OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            .Take(limit)
            .ToListAsync(ct);
        return entities.Select(CarbIntakeMapper.ToDomainModel).ToList();
    }

    public async Task<int> DeleteWrittenAsync(
        string dataSource, IReadOnlyCollection<Guid> ids, WriteOrigin origin, CancellationToken ct = default)
    {
        if (ids.Count == 0) return 0;
        Guid[] rows = [.. ids.Distinct()];
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx,
            ctx.CarbIntakes.Where(e => e.DataSource == dataSource && rows.Contains(e.Id)),
            $"data_source={dataSource};id={string.Join(",", rows)}",
            DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <remarks>
    /// A new food log is refused beside a live one in its other form, which no index would refuse
    /// (<see cref="FoodLogForms"/>).
    /// </remarks>
    protected override Task<int> SaveWriteAsync(
        NocturneDbContext ctx, CarbIntakeEntity written, DateTime? vacatedAt, StreamFlips flips, CancellationToken ct) =>
        ctx.Entry(written).State != EntityState.Added || !FoodLogForms.Has(written.SyncIdentifier)
            ? base.SaveWriteAsync(ctx, written, vacatedAt, flips, ct)
            : ctx.ExecuteInTransactionJudgedByCommitAsync(
                async token =>
                {
                    await ctx.LockFoodLogsAsync(token);
                    var live = await ctx.LiveFoodLogKeysAsync([written.SyncIdentifier!], token);
                    if (live.Any(key => key.DataSource == written.DataSource))
                        throw RecreationBlockedException.ForSyncKey(nameof(CarbIntake), written.DataSource!, written.SyncIdentifier!);
                    return await base.SaveWriteAsync(ctx, written, vacatedAt, flips, token);
                },
                standsWithoutCheck: _ => false,
                ct: ct);

    /// <remarks>
    /// The batch counterpart of <see cref="SaveWriteAsync"/>: a food log whose other form is live, or which the batch
    /// brings in both forms, is left out as one the user deleted is. Of two in the batch the last counts, as of two
    /// with one key. A hold replaces the other form in its own transaction (<see cref="HoldFoodLogAsync"/>).
    /// </remarks>
    protected override async Task<UpsertSplit> SplitUpsertsAsync(
        NocturneDbContext ctx, List<CarbIntakeEntity> entities, IReadOnlySet<Guid> matchedByLegacyId, CancellationToken ct)
    {
        var logs = Holding.Value
            ? []
            : entities.Where(e => e.DataSource is not null && FoodLogForms.Has(e.SyncIdentifier)).ToList();
        if (logs.Count == 0)
            return await base.SplitUpsertsAsync(ctx, entities, matchedByLegacyId, ct);

        await ctx.LockFoodLogsAsync(ct);
        var held = (await ctx.LiveFoodLogKeysAsync(logs.Select(e => e.SyncIdentifier!), ct)).ToHashSet();
        HashSet<CarbIntakeEntity> refused = [];
        foreach (var log in Enumerable.Reverse(logs))
        {
            var key = (log.DataSource!, log.SyncIdentifier!);
            if (!held.Contains(key) && FoodLogCarbs.FormsOf(log.SyncIdentifier!).Any(form => held.Contains((log.DataSource!, form))))
                refused.Add(log);
            else
                held.Add(key);
        }

        var split = await base.SplitUpsertsAsync(ctx, [.. entities.Where(e => !refused.Contains(e))], matchedByLegacyId, ct);
        return split with { SkippedDeleted = split.SkippedDeleted + refused.Count };
    }

    private static readonly AsyncLocal<bool> Holding = new();

    /// <inheritdoc />
    public async Task<CarbIntake?> HoldFoodLogAsync(
        Guid servedId, CarbIntake held, WriteOrigin origin, CancellationToken ct = default)
    {
        Holding.Value = true;
        var written = await AgainAfterAnEditAsync(() => MoveHereAsync(
            held, [new FoodLogRetirement(Retirement(servedId, $"food_log_held;id={servedId}"), servedId, held)], origin, ct));
        if (written.Count == 0)
            return null;
        await ReportWrittenAsync([typeof(TreatmentFood)]);
        return written[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, ReplacedFoodLog>> GetReplacedFoodLogsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var found = new Dictionary<string, ReplacedFoodLog>(StringComparer.Ordinal);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var logs = ctx.CarbIntakes.IncludingDeleted().AsNoTracking()
            .Where(e => e.SyncIdentifier != null && e.SyncIdentifier.StartsWith(FoodLogCarbs.SyncIdentifierPrefix));
        foreach (var chunk in ids.Where(ReplacedFoodLog.MayBeNamedBy).Distinct(StringComparer.Ordinal).Chunk(LegacyWireIdLookups.IdsPerStatement))
        {
            var named = chunk.ToDictionary(id => id, Naming, StringComparer.Ordinal);
            var (replaced, held) = await ctx.WriteWithHistoryClampLiftedAsync(async token =>
            {
                var rows = await logs
                    .Where(e => e.DeletedAt != null && e.SyncIdentifier!.EndsWith(FoodLogCarbs.LiveSuffix))
                    .Where(LegacyWireIdLookups.AnyOf(named.Values))
                    .ToListAsync(token);
                var keys = rows.Select(e => HeldKeyOf(e.SyncIdentifier!)).Distinct().ToList();
                var copies = await logs.Where(e => keys.Contains(e.SyncIdentifier!))
                    .Select(e => new { e.DataSource, Key = e.SyncIdentifier! })
                    .ToListAsync(token);
                return (rows, copies);
            }, ct);
            if (held.Count == 0)
                continue;

            var heldKeys = held.Select(h => h.Key).Distinct().ToList();
            var shown = await ctx.CarbIntakes.AsNoTracking().Where(e => heldKeys.Contains(e.SyncIdentifier!)).ToListAsync(ct);
            foreach (var (id, names) in named)
            {
                if (replaced.Find(names.Compile().Invoke) is not { } log || !held.Exists(h => h.DataSource == log.DataSource && h.Key == HeldKeyOf(log.SyncIdentifier!)))
                    continue;
                var live = shown.Find(e => e.DataSource == log.DataSource && e.SyncIdentifier == HeldKeyOf(log.SyncIdentifier!));
                found[id] = new ReplacedFoodLog(live is null ? null : CarbIntakeMapper.ToDomainModel(live));
            }
        }

        return found;

        static Expression<Func<CarbIntakeEntity, bool>> Naming(string id)
        {
            if (Guid.TryParse(id, out var row))
                return e => e.Id == row;
            return MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high)
                ? e => e.Id >= low && e.Id <= high
                : e => e.SyncIdentifier == id;
        }

        static string HeldKeyOf(string key) => key[..^FoodLogCarbs.LiveSuffix.Length] + FoodLogCarbs.HeldSuffix;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<KeyedCarbs>> GetKeyedCarbsAsync(string dataSource, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.CarbIntakes.AsNoTracking()
            .Where(e => e.DataSource == dataSource && e.LegacyId != null)
            .Select(e => new KeyedCarbs(e.LegacyId!, e.Timestamp, e.Carbs, e.SyncIdentifier))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task HandOverFoodsAsync(
        Guid fromId, Guid toId, IReadOnlyCollection<MealFood>? foods = null, CancellationToken ct = default)
    {
        var lines = foods?.Select(food => food.LineId).ToList();
        var entries = foods?.Select(food => food.EntryId).OfType<Guid>().ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        await ctx.ExecuteInTransactionJudgedByCommitAsync(
            token => ctx.WriteWithHistoryClampLiftedAsync(
                inner => ctx.MoveFoodsAsync(
                    ctx.TreatmentFoods.Where(line => line.CarbIntakeId == fromId && (lines == null || lines.Contains(line.Id))),
                    ctx.ConnectorFoodEntries.Where(entry => entry.MatchedCarbIntakeId == fromId && (entries == null || entries.Contains(entry.Id))),
                    toId, inner),
                token),
            standsWithoutCheck: _ => false,
            ct: ct);
        await ReportWrittenAsync([typeof(TreatmentFood)]);
    }

    /// <summary>The deleted intakes of <paramref name="dataSource"/> that have a food, but for those a person deleted.</summary>
    private static IQueryable<CarbIntakeEntity> DeletedWithFood(NocturneDbContext ctx, string dataSource) =>
        ctx.CarbIntakes.IncludingDeleted()
            .Where(e => e.DataSource == dataSource && e.DeletedAt != null
                && !EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty)
                && (ctx.TreatmentFoods.Any(line => line.CarbIntakeId == e.Id)
                    || ctx.ConnectorFoodEntries.Any(entry =>
                        entry.Status == ConnectorFoodEntryStatus.Matched && entry.MatchedCarbIntakeId == e.Id)));

    /// <inheritdoc />
    public async Task<IReadOnlyList<FoodHandOver>> FindFoodHandOversAsync(string dataSource, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var deleted = await DeletedWithFood(ctx, dataSource).AsNoTracking()
            .OrderBy(e => e.Timestamp).ThenBy(e => e.LegacyId).ThenBy(e => e.Id).ToListAsync(ct);
        if (deleted.Count == 0)
            return [];

        var times = deleted.Select(e => e.Timestamp).Distinct().ToList();
        var free = (await ctx.ReadPlannedForAsync(times.Count, token => ctx.CarbIntakes.AsNoTracking()
                .Where(e => e.DataSource == dataSource && times.Contains(e.Timestamp)
                    && !ctx.TreatmentFoods.Any(line => line.CarbIntakeId == e.Id)
                    && !ctx.ConnectorFoodEntries.Any(entry => entry.MatchedCarbIntakeId == e.Id))
                .OrderBy(e => e.LegacyId).ThenBy(e => e.Id).ToListAsync(token), ct))
            .GroupBy(e => e.Timestamp).ToDictionary(group => group.Key, group => group.ToList());
        CarbIntakeEntity? Take(CarbIntakeEntity from, double carbs)
        {
            var again = free.GetValueOrDefault(from.Timestamp)?
                .Find(e => e.SysCreatedAt >= from.DeletedAt && Math.Abs(e.Carbs - carbs) < SameCarbs);
            if (again is not null)
                free[from.Timestamp].Remove(again);
            return again;
        }

        var given = new List<FoodHandOver>();
        var left = new List<CarbIntakeEntity>();
        foreach (var from in deleted)
        {
            if (Take(from, from.Carbs) is { } to)
                Give(from, to, null);
            else
                left.Add(from);
        }

        if (left.Exists(from => free.GetValueOrDefault(from.Timestamp) is { Count: > 0 }))
        {
            var ids = left.Select(e => e.Id).ToList();
            var lines = (await ctx.ReadPlannedForAsync(ids.Count, token => ctx.TreatmentFoods.AsNoTracking()
                    .Where(line => ids.Contains(line.CarbIntakeId) && !line.CarbsUnknown)
                    .OrderBy(line => line.Id)
                    .ToListAsync(token), ct))
                .ToLookup(line => line.CarbIntakeId);
            var entries = ctx.ConnectorFoodEntries.Where(entry => ids.Contains(entry.MatchedCarbIntakeId!.Value));
            var entryOf = (await ctx.EntryLinesAsync(entries, ct)).ToDictionary(food => food.LineId, food => food.EntryId);
            foreach (var (from, line) in left.SelectMany(from => lines[from.Id].Select(line => (from, line))))
            {
                if (Take(from, (double)line.Carbs) is { } to)
                    Give(from, to, [new MealFood(line.Id, entryOf.GetValueOrDefault(line.Id))]);
            }
        }

        return given;

        void Give(CarbIntakeEntity from, CarbIntakeEntity to, IReadOnlyList<MealFood>? foods) =>
            given.Add(new FoodHandOver(CarbIntakeMapper.ToDomainModel(from), CarbIntakeMapper.ToDomainModel(to), foods));
    }

    /// <summary>Two ways to read one amount of carbs can end in another last digit.</summary>
    private const double SameCarbs = 0.005;

    /// <inheritdoc />
    public async Task<int> ReleaseFoodsOfDeletedAsync(string dataSource, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var released = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var gone = DeletedWithFood(ctx, dataSource);
                var ids = await ctx.ConnectorFoodEntries
                    .Where(entry => entry.Status == ConnectorFoodEntryStatus.Matched && gone.Any(e => e.Id == entry.MatchedCarbIntakeId))
                    .Select(entry => entry.Id).ToListAsync(token);
                if (ids.Count == 0)
                    return 0;

                await ctx.PlanForEachArrayAsync(ids.Count, token);
                var lines = (await ctx.EntryLinesAsync(ctx.ConnectorFoodEntries.Where(entry => ids.Contains(entry.Id)), token))
                    .Select(food => food.LineId).ToList();
                await ctx.TreatmentFoods.PurgeAsync(line => lines.Contains(line.Id), token);
                var now = ctx.Clock.GetUtcNow();
                return await ctx.ConnectorFoodEntries
                    .Where(entry => ids.Contains(entry.Id))
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(entry => entry.Status, ConnectorFoodEntryStatus.Pending)
                            .SetProperty(entry => entry.MatchedCarbIntakeId, (Guid?)null)
                            .SetProperty(entry => entry.ResolvedAt, (DateTimeOffset?)null)
                            .SetProperty(entry => entry.SysUpdatedAt, now.UtcDateTime),
                        token);
            },
            standsWithoutCheck: count => count == 0,
            ct: ct);
        if (released > 0)
            await ReportWrittenAsync([typeof(TreatmentFood)]);
        return released;
    }

    /// <summary>The retirement of a served food log's row, with what hangs on it handed to the held row.</summary>
    private sealed class FoodLogRetirement(RecordRetirement row, Guid servedId, CarbIntake held) : RecordRetirement
    {
        /// <remarks>
        /// A served row that is not live any more was deleted or already replaced, and what the caller read of it is
        /// old. A live one says the log is not deleted, so an earlier delete of its held form no longer holds its key.
        /// </remarks>
        public override async Task<bool> LockAsync(NocturneDbContext ctx, CancellationToken ct)
        {
            await DuplicateGroupPrimaries.LockGroupsOfAsync(ctx, RecordType.CarbIntake, [servedId], ct);
            if (!await row.LockAsync(ctx, ct) || !await ctx.CarbIntakes.AnyAsync(e => e.Id == servedId, ct))
                return false;

            await ctx.ReleaseFoodLogKeysAsync([(held.DataSource!, held.SyncIdentifier!)], ct);
            return true;
        }

        public override async Task<DateTime?> RetireAsync(NocturneDbContext ctx, CancellationToken ct)
        {
            if (await row.RetireAsync(ctx, ct) is not { } retiredAt)
                return null;

            await ctx.WriteWithHistoryClampLiftedAsync(
                async token =>
                {
                    var heldId = await ctx.CarbIntakes
                        .Where(e => e.DataSource == held.DataSource && e.SyncIdentifier == held.SyncIdentifier)
                        .Select(e => e.Id).SingleAsync(token);
                    return await ctx.MoveFoodsAsync(
                        ctx.TreatmentFoods.Where(line => line.CarbIntakeId == servedId),
                        ctx.ConnectorFoodEntries.Where(entry => entry.MatchedCarbIntakeId == servedId), heldId, token);
                },
                ct);
            return retiredAt;
        }

        public override Task AnnounceAsync(WriteOrigin origin, CancellationToken ct) =>
            row.AnnounceAsync(origin, ct);
    }

    public async Task RecordRemovalAsync(int count, string scope, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        await ctx.RecordBulkDeleteSummaryAsync<CarbIntakeEntity>(count, scope, AuditContext, ct);
    }
}
