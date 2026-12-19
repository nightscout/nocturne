using System.Linq.Expressions;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// PostgreSQL repository for StateSpan operations
/// </summary>
public class StateSpanRepository : IStateSpanRepository
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly IDuplicateLinker _linker;
    private readonly IAuditContext _auditContext;
    private readonly ILogger<StateSpanRepository> _logger;
    private readonly IRecordChangePublisher? _changes;
    private readonly IHeldByAnotherSourceTally? _held;

    /// <summary>
    ///     Categories whose spans are device-reported states: a pump that reports its mode as a
    ///     stream of short readings — a retry every couple of minutes, a mode confirmed again at
    ///     each sync — describes one continuous state in many rows. Those rows fold into one span
    ///     at write time (<see cref="TryFoldIntoNeighbourAsync"/>). Patient-entered categories
    ///     (exercise, illness, travel) are left as entered: two workouts back to back are two.
    ///     Overrides are not folded either: every override carries the same <c>Custom</c> state
    ///     and differs only by name, so two adjacent ones are as likely two overrides as one.
    /// </summary>
    private static readonly HashSet<string> FoldableCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(StateSpanCategory.PumpMode),
        nameof(StateSpanCategory.PumpConnectivity),
    };

    /// <summary>
    ///     How far apart two same-state spans may sit and still be one state. A minute absorbs the
    ///     minute rounding of an export and the second-level jitter of a device clock; a longer
    ///     gap is a real interruption the timeline should show.
    /// </summary>
    public static readonly TimeSpan FoldTolerance = TimeSpan.FromMinutes(1);

    private const string FoldedSpansKey = "foldedSpans";

    /// <summary>
    /// Every <see cref="StateSpanCategory"/> name outside <see cref="StateSpanOrigin.ActivityCategories"/>.
    /// </summary>
    private static readonly List<string> NonActivityCategories =
        StateSpanMapper.CategoryNames.Except(StateSpanOrigin.ActivityCategories).ToList();

    /// <summary>
    /// Open spans per non-exclusive category that <see cref="GetByCategories"/> returns from
    /// before its window.
    /// </summary>
    private const int OpenCarryInLimit = 10;

    /// <summary>
    /// Exclusive categories whose open spans exclude each other only within a partition: in PumpMode, a
    /// line (<see cref="PumpModeLines"/>), told apart by whether it is the suspension line.
    /// </summary>
    private static readonly Dictionary<string, Expression<Func<StateSpanEntity, bool>>>
        CarryInPartitions = new(StringComparer.OrdinalIgnoreCase)
        {
            [nameof(StateSpanCategory.PumpMode)] = StateSpanSuccession.OnLine(PumpModeLine.Suspension),
        };

    /// <summary>
    /// Initializes a new instance of the StateSpanRepository class
    /// </summary>
    /// <param name="contexts">Creates the contexts the repository reads and writes through</param>
    /// <param name="linker">Links committed inserts into their duplicate groups</param>
    /// <param name="auditContext">The audit context for tracking mutations</param>
    /// <param name="logger">Logger instance</param>
    /// <param name="changes">Told of each committed state span write, when registered</param>
    /// <param name="held">Counts each span a connector sent that a row of another source holds, when registered</param>
    public StateSpanRepository(
        INocturneDbContextFactory contexts,
        IDuplicateLinker linker,
        IAuditContext auditContext,
        ILogger<StateSpanRepository> logger,
        IRecordChangePublisher? changes = null,
        IHeldByAnotherSourceTally? held = null
    )
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _linker = linker;
        _auditContext = auditContext;
        _logger = logger;
        _changes = changes;
        _held = held;
    }

    /// <summary>
    /// Publishes the spans a committed write created, updated and deleted, with its <paramref name="origin"/>:
    /// an update that moved a span to another category names the old form among the deleted, under the id
    /// the span keeps. Uncancellable, as <see cref="RecordChangePublisherExtensions.PublishWrittenAsync"/>.
    /// </summary>
    private Task PublishAsync(
        WriteOrigin origin,
        IReadOnlyList<StateSpan>? created = null,
        IReadOnlyList<StateSpan>? updated = null,
        IReadOnlyList<StateSpan>? deleted = null) =>
        PublishAsync(RecordsChanged.Of(origin, created, updated, deleted));

    private Task PublishAsync(RecordsChanged change) =>
        _changes?.PublishAsync(change, CancellationToken.None) ?? Task.CompletedTask;

    /// <summary>The span <paramref name="row"/> is before an edit moves it to <paramref name="category"/>, or none when it stays.</summary>
    private static IReadOnlyList<StateSpan> VacatedBy(StateSpanEntity row, StateSpanCategory category) =>
        row.Category == category.ToString() ? [] : [StateSpanMapper.ToDomainModel(row)];

    /// <summary>The tracked <paramref name="rows"/> whose pending save writes something beside the stamps.</summary>
    private static List<StateSpanEntity> ChangedOf(NocturneDbContext db, IEnumerable<StateSpanEntity> rows)
    {
        db.ChangeTracker.DetectChanges();
        return [.. rows.Where(row => !NocturneDbContext.WritesNothing(db.Entry(row)))];
    }

    /// <summary>
    /// Get state spans with optional filtering
    /// </summary>
    /// <param name="category">Optional category filter.</param>
    /// <param name="state">Optional state name filter.</param>
    /// <param name="from">Optional start date filter (includes spans ending after this date).</param>
    /// <param name="to">Optional end date filter (includes spans starting before this date).</param>
    /// <param name="source">Optional source filter.</param>
    /// <param name="active">Optional filter for active (open-ended) vs completed spans.</param>
    /// <param name="count">The maximum number of spans to return.</param>
    /// <param name="skip">The number of spans to skip.</param>
    /// <param name="descending">Whether to sort by start timestamp descending.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of state spans.</returns>
    public async Task<IEnumerable<StateSpan>> GetStateSpansAsync(
        StateSpanCategory? category = null,
        string? state = null,
        DateTime? from = null,
        DateTime? to = null,
        string? source = null,
        bool? active = null,
        int count = 100,
        int skip = 0,
        bool descending = true,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await PageAsync(
            db, BuildFilteredQuery(db, category, state, from, to, source, active),
            count, skip, descending, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<StateSpan>> GetStateSpansInCategoriesAsync(
        IReadOnlyCollection<StateSpanCategory> categories,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active,
        int count,
        int skip,
        bool descending,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await PageAsync(
            db, InCategories(BuildFilteredQuery(db, null, state, from, to, source, active), categories),
            count, skip, descending, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> CountStateSpansInCategoriesAsync(
        IReadOnlyCollection<StateSpanCategory> categories,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await InCategories(BuildFilteredQuery(db, null, state, from, to, source, active), categories)
            .CountAsync(cancellationToken);
    }

    private static IQueryable<StateSpanEntity> InCategories(
        IQueryable<StateSpanEntity> query, IReadOnlyCollection<StateSpanCategory> categories)
    {
        var names = categories.Select(c => c.ToString()).ToList();
        return query.Where(s => names.Contains(s.Category));
    }

    private static async Task<IEnumerable<StateSpan>> PageAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> query, int count, int skip, bool descending, CancellationToken cancellationToken)
    {
        var ordered = descending
            ? query.OrderByDescending(s => s.StartTimestamp).ThenByDescending(s => s.Id)
            : query.OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id);

        var entities = await ordered
            .Skip(skip)
            .Take(count)
            .ToListAsync(cancellationToken);

        return [.. entities.Select(s => Served(db, s))];
    }

    /// <inheritdoc />
    public async Task<int> CountStateSpansAsync(
        StateSpanCategory? category = null,
        string? state = null,
        DateTime? from = null,
        DateTime? to = null,
        string? source = null,
        bool? active = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var query = BuildFilteredQuery(db, category, state, from, to, source, active);
        return await query.CountAsync(cancellationToken);
    }

    /// <summary>
    /// The live spans the reader of <paramref name="db"/> may read, as it may know them. A share knows a span's bounds
    /// and kind, and a clamped one no start before its window. The rest is left out before a query filters or orders by
    /// it, so a share cannot learn it by asking for a source, or for the spans that began by a time.
    /// </summary>
    private static IQueryable<StateSpanEntity> Readable(NocturneDbContext db)
    {
        var spans = db.StateSpans.AsNoTracking();
        if (!db.IsShareContext)
            return spans;

        DateTime? from = db.HistoryClamped ? db.Clock.GetUtcNow().UtcDateTime - HistoryClamp.Window : null;
        var startFloor = from ?? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        return spans
            .Where(s => from == null || s.EndTimestamp == null || s.EndTimestamp >= from)
            .Select(s => new StateSpanEntity
            {
                Id = s.Id,
                Category = s.Category,
                State = s.State,
                StartTimestamp = EF.Functions.Greatest(s.StartTimestamp, startFloor),
                EndTimestamp = s.EndTimestamp,
                IsDuplicate = s.IsDuplicate,
                Source = null,
                MetadataJson = null,
            });
    }

    /// <summary><paramref name="row"/> of <see cref="Readable"/> as the reader of <paramref name="db"/> is served it.</summary>
    private static StateSpan Served(NocturneDbContext db, StateSpanEntity row)
    {
        var span = StateSpanMapper.ToDomainModel(row);
        return db.IsShareContext
            ? new StateSpan { Category = span.Category, State = span.State, StartTimestamp = span.StartTimestamp, EndTimestamp = span.EndTimestamp }
            : span;
    }

    private static IQueryable<StateSpanEntity> BuildFilteredQuery(
        NocturneDbContext db,
        StateSpanCategory? category,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active)
    {
        var query = Readable(db);

        if (category.HasValue)
            query = query.Where(s => s.Category == category.Value.ToString());

        if (!string.IsNullOrEmpty(state))
            query = query.Where(s => s.State == state);

        if (!string.IsNullOrEmpty(source))
            query = query.Where(s => s.Source == source);

        query = query.OverlapsWindow(s => s.StartTimestamp, s => s.EndTimestamp, from, to);

        if (active.HasValue)
        {
            if (active.Value)
                query = query.Where(s => s.EndTimestamp == null);
            else
                query = query.Where(s => s.EndTimestamp != null);
        }

        query = query.ExcludeDuplicates();

        return query;
    }

    /// <summary>
    /// Get a specific state span by ID
    /// </summary>
    /// <param name="id">The unique identifier (GUID or legacy string ID).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The state span, or null if not found. A share is served no span's id, so it finds none.</returns>
    public async Task<StateSpan?> GetStateSpanByIdAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        var forms = LegacyIdCase.LookupForms(id);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if (db.IsShareContext)
            return null;

        var entity = await db.StateSpans.AsNoTracking().FirstOrDefaultAsync(
            s => s.LegacyId != null && forms.Contains(s.LegacyId),
            cancellationToken
        );

        if (entity == null && Guid.TryParse(id, out var guidId))
        {
            entity = await db.StateSpans.AsNoTracking().FirstOrDefaultAsync(
                s => s.Id == guidId,
                cancellationToken
            );
        }

        return entity != null ? StateSpanMapper.ToDomainModel(entity) : null;
    }

    /// <inheritdoc />
    public async Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        if (await TryFoldIntoNeighbourAsync(stateSpan, origin, cancellationToken) is { } folded)
            return folded;

        var upsert = (await UpsertBatchAsync([stateSpan], origin, keyed: true, cancellationToken))[0];
        return upsert.HeldByAnotherSource
            ? throw new RecreationBlockedException(
                nameof(StateSpan), RecreationBlockedException.LegacyIdIdentity(stateSpan.OriginalId!))
            : upsert.Span;
    }

    /// <summary>
    ///     Absorbs <paramref name="incoming"/> into a stored span of the same category, state and
    ///     source that touches it — overlapping, or within <see cref="FoldTolerance"/> on either
    ///     side — by widening that span to cover both. Returns the widened span, or null when there
    ///     is nothing to fold into. Only connector-keyed, closed spans fold: a span without an
    ///     <c>OriginalId</c> is a person's own entry, and an open span says nothing about when the
    ///     state ended, so a later same-state reading supersedes it (see the caller) rather than
    ///     claiming the state ran unbroken in between.
    /// </summary>
    /// <remarks>
    ///     Folding is what makes a stream of short same-state readings one span, and what keeps a
    ///     re-read idempotent without remembering which ids were absorbed: a folded reading, seen
    ///     again, lies inside the span it widened and folds again to no effect. The number of
    ///     readings that widened the span is kept in its metadata.
    /// </remarks>
    private async Task<StateSpan?> TryFoldIntoNeighbourAsync(
        StateSpan incoming, WriteOrigin origin, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(incoming.OriginalId) || string.IsNullOrEmpty(incoming.State)) return null;
        if (!FoldableCategories.Contains(incoming.Category.ToString())) return null;

        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if ((await LoadGoverningSpansAsync(db, [incoming.OriginalId], cancellationToken)).Count > 0) return null;

        var category = incoming.Category.ToString();
        var start = incoming.StartTimestamp;
        var end = incoming.EndTimestamp;
        var reachStart = start - FoldTolerance;
        var reachEnd = (end ?? start) + FoldTolerance;

        var neighbour = await db.StateSpans
            .Where(s => s.Category == category
                        && s.State == incoming.State
                        && s.Source == incoming.Source
                        && s.SupersededById == null
                        && s.EndTimestamp != null
                        && s.StartTimestamp <= reachEnd
                        && s.EndTimestamp >= reachStart)
            .OrderBy(s => s.StartTimestamp)
            .FirstOrDefaultAsync(cancellationToken);
        if (neighbour == null) return null;

        var widened = false;
        if (start < neighbour.StartTimestamp)
        {
            neighbour.StartTimestamp = start;
            widened = true;
        }

        if (end == null || end > neighbour.EndTimestamp)
        {
            neighbour.EndTimestamp = end;
            widened = true;
        }

        // A reading that lies inside the span already — a re-read, or a retry nested in a longer
        // report — changes nothing and is not counted.
        if (!widened) return StateSpanMapper.ToDomainModel(neighbour);

        MarkFolded(neighbour, 1, DateTime.UtcNow);
        await db.SaveChangesAsync(cancellationToken);

        _logger.LogDebug(
            "Folded {Category}/{State} span {OriginalId} into {NeighbourId} ({Start:O}..{End:O})",
            category, incoming.State, incoming.OriginalId, neighbour.Id, neighbour.StartTimestamp, neighbour.EndTimestamp);

        return StateSpanMapper.ToDomainModel(neighbour);
    }

    /// <inheritdoc />
    public async Task<StateSpanFoldResult> FoldStoredSpansAsync(CancellationToken cancellationToken = default)
    {
        var result = new StateSpanFoldResult();
        var categories = FoldableCategories.ToList();

        await using var db = await _contexts.CreateAsync(cancellationToken);
        var spans = await db.StateSpans
            .Where(s => categories.Contains(s.Category)
                        && s.LegacyId != null
                        && s.EndTimestamp != null
                        && s.SupersededById == null)
            .OrderBy(s => s.Category).ThenBy(s => s.Source).ThenBy(s => s.State).ThenBy(s => s.StartTimestamp)
            .ToListAsync(cancellationToken);
        result.Examined = spans.Count;

        var now = DateTime.UtcNow;
        foreach (var run in spans.GroupBy(s => (s.Category, s.Source, s.State)))
        {
            StateSpanEntity? keeper = null;
            var absorbedIntoKeeper = 0;

            foreach (var span in run)
            {
                if (keeper != null && span.StartTimestamp <= keeper.EndTimestamp!.Value + FoldTolerance)
                {
                    if (span.EndTimestamp > keeper.EndTimestamp)
                        keeper.EndTimestamp = span.EndTimestamp;
                    span.DeletedAt = now;
                    absorbedIntoKeeper++;
                    result.Removed++;
                    continue;
                }

                if (keeper != null && absorbedIntoKeeper > 0)
                {
                    MarkFolded(keeper, absorbedIntoKeeper, now);
                    result.Widened++;
                }

                keeper = span;
                absorbedIntoKeeper = 0;
            }

            if (keeper != null && absorbedIntoKeeper > 0)
            {
                MarkFolded(keeper, absorbedIntoKeeper, now);
                result.Widened++;
            }
        }

        if (result.Removed > 0)
            await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Folded stored state spans: {Examined} examined, {Widened} widened, {Removed} removed",
            result.Examined, result.Widened, result.Removed);
        return result;
    }

    /// <summary>
    ///     Counts <paramref name="absorbed"/> more readings into the folded-span count in
    ///     <paramref name="keeper"/>'s metadata and re-derives the duration stored there.
    /// </summary>
    private static void MarkFolded(StateSpanEntity keeper, int absorbed, DateTime now)
    {
        var metadata = MapperHelpers.DeserializeJson<Dictionary<string, object>>(keeper.MetadataJson) ?? new Dictionary<string, object>();
        var before = metadata.TryGetValue(FoldedSpansKey, out var raw) && raw is System.Text.Json.JsonElement je && je.TryGetInt32(out var n) ? n : 0;
        metadata[FoldedSpansKey] = before + absorbed;
        if (metadata.ContainsKey("durationSeconds"))
            metadata["durationSeconds"] = keeper.EndTimestamp is { } end ? (long)(end - keeper.StartTimestamp).TotalSeconds : 0L;
        keeper.MetadataJson = System.Text.Json.JsonSerializer.Serialize(metadata);
        keeper.UpdatedAt = now;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpanUpsert>> BulkUpsertAsync(
        IEnumerable<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => await UpsertBatchAsync(stateSpans.ToList(), origin, keyed: false, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan?>> UpdateStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        AtRecordTime(stateSpans);
        var ids = stateSpans.Select(s => s.Id).OfType<string>().Distinct().ToList();
        if (ids.Count == 0)
            return [.. stateSpans.Select(_ => (StateSpan?)null)];

        var guids = ids.Select(id => Guid.TryParse(id, out var guid) ? guid : (Guid?)null).OfType<Guid>().ToList();
        var forms = LegacyIdCase.LookupForms(ids);
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await db.StateSpans
            .Where(s => (s.LegacyId != null && forms.Contains(s.LegacyId)) || guids.Contains(s.Id))
            .ToListAsync(cancellationToken);
        var byOriginalId = FirstArrivedByKey(entities.Where(e => e.LegacyId != null));
        var byId = entities.ToDictionary(e => e.Id.ToString(), StringComparer.OrdinalIgnoreCase);
        var superseders = await db.SupersedersAsync(entities, cancellationToken);
        var tracked = entities.ToDictionary(e => e.Id);

        var updated = new List<StateSpanEntity?>(stateSpans.Count);
        var vacated = new List<StateSpan>();
        var mapped = new List<(StateSpanEntity Entity, StateSpan Sent, DateTime? SupersededEnd)>();
        foreach (var stateSpan in stateSpans)
        {
            var entity = stateSpan.Id is { } id ? byOriginalId.GetValueOrDefault(LegacyIdCase.Stored(id)!) ?? byId.GetValueOrDefault(id) : null;
            updated.Add(entity);
            if (entity is null)
                continue;

            // A fold hands back the spans it read, so an end it left alone is the stored one, not an upload's.
            if (stateSpan.EndTimestamp != entity.EndTimestamp)
                mapped.Add((entity, stateSpan, StateSpanSupersessionExtensions.SupersededEnd(entity, superseders)));
            vacated.AddRange(VacatedBy(entity, stateSpan.Category));
            entity.EditKeepingSyncKey(() => StateSpanMapper.UpdateEntity(entity, stateSpan));
        }

        // Ends are decided once every span is mapped, so a superseder the fold moves is judged where it now starts.
        var leftOpen = new List<StateSpanEntity>();
        var endingNothing = new List<Guid>();
        foreach (var (entity, sent, supersededEnd) in mapped)
        {
            var by = entity.SupersededById;
            (entity.EndTimestamp, entity.SupersededById) = StateSpanSupersessionExtensions.UploadedEnd(
                entity, sent, supersededEnd,
                by is { } named ? tracked.GetValueOrDefault(named) ?? superseders.GetValueOrDefault(named) : null);
            if (supersededEnd is not null && entity.EndTimestamp is null)
                leftOpen.Add(entity);
            if (StateSpanSuccession.EndsNothing(entity))
                endingNothing.Add(entity.Id);
        }

        var changed = ChangedOf(db, updated.OfType<StateSpanEntity>());
        await db.SaveUploadAsync(endingNothing, leftOpen, db.SaveChangesAsync, cancellationToken);
        IReadOnlyList<StateSpan?> committed = [.. updated.Select(e => e is null ? null : StateSpanMapper.ToDomainModel(e))];
        await PublishCommittedAsync(
            RecordsChanged.Of<StateSpan>(origin, updated: [.. changed.Select(StateSpanMapper.ToDomainModel)], deleted: vacated),
            committed);
        return committed;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Every row is mapped before any end is decided, so a superseder the rewrite moves is judged where it
    /// now starts. A row that keeps a superseded end whose superseder moved is written open, and every row
    /// then settles with its neighbours (<see cref="StateSpanSupersessionExtensions.SaveUploadAsync"/>).
    /// </remarks>
    public async Task<IReadOnlyList<string>> RewriteFromUpstreamAsync(
        string source,
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        AtRecordTime(stateSpans);
        var sent = stateSpans
            .Where(s => !string.IsNullOrEmpty(s.OriginalId))
            .GroupBy(s => s.OriginalId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        if (sent.Count == 0)
            return [];

        var ids = LegacyIdCase.LookupForms(sent.Keys);
        string[] categories = [.. DecomposedTreatmentKeys.TreatmentSpanCategories];
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var (written, updated, vacated) = await db.ExecuteInTransactionAsync(async ct =>
        {
            var rows = await db.StateSpans
                .Where(s => s.Source == source
                    && s.LegacyId != null && ids.Contains(s.LegacyId) && categories.Contains(s.Category))
                .ToListAsync(ct);
            var superseders = await db.SupersedersAsync(rows, ct);
            var supersededEnds = rows
                .Where(r => StateSpanSupersessionExtensions.SupersededEnd(r, superseders) is not null)
                .ToDictionary(r => r.Id, r => (End: r.EndTimestamp, By: r.SupersededById!.Value));
            List<Guid> moved = [.. rows
                .Where(r => r.StartTimestamp != sent[r.LegacyId!].StartTimestamp
                    || r.Category != sent[r.LegacyId!].Category.ToString())
                .Select(r => r.Id)];
            var vacated = new List<StateSpan>();
            foreach (var row in rows)
            {
                vacated.AddRange(VacatedBy(row, sent[row.LegacyId!].Category));
                row.UpsertKeepingSyncKey(() => StateSpanMapper.UpdateEntity(row, sent[row.LegacyId!]));
            }

            var byId = rows.ToDictionary(r => r.Id);
            foreach (var row in rows)
            {
                var superseded = supersededEnds.TryGetValue(row.Id, out var ended);
                (row.EndTimestamp, row.SupersededById) = StateSpanSupersessionExtensions.UploadedEnd(
                    row, sent[row.LegacyId!],
                    superseded ? ended.End : null,
                    superseded ? byId.GetValueOrDefault(ended.By) ?? superseders[ended.By] : null);
            }

            var changed = ChangedOf(db, rows);
            await db.SaveUploadAsync(moved, rows, db.SaveChangesAsync, ct);
            return (
                Written: rows.Select(r => r.LegacyId!).ToList(),
                Updated: (IReadOnlyList<StateSpan>)[.. changed.Select(StateSpanMapper.ToDomainModel)],
                Vacated: (IReadOnlyList<StateSpan>)vacated);
        }, ct: cancellationToken);

        if (written.Count > 0)
            await PublishAsync(origin, updated: updated, deleted: vacated);
        return written;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> GetStateSpansAroundAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var spans = FoldRows(db, category);
        var query = spans.OverlapsWindow(
            s => s.StartTimestamp, s => s.EndTimestamp, from, through, open: OpenSpanRule.AlwaysRead);
        foreach (var source in followingSources.Select(s => string.IsNullOrEmpty(s) ? null : s).Distinct())
        {
            var after = spans.Where(s => s.StartTimestamp > through);
            if (source is not null)
                after = after.Where(s => s.Source == source);
            query = query.Concat(after.OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id).Take(following));
        }

        return [.. (await query.ToListAsync(cancellationToken)).DistinctBy(s => s.Id).Select(StateSpanMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// One recursive statement on PostgreSQL. Each link is found through the span that starts where the last
    /// one read starts and the pointer to it, both indexed equalities, where a link found by its end would
    /// scan every span of the category per link. The first suspension after each time is the first visible
    /// span after it that is one, read in start order through <c>ix_state_spans_tenant_visible_start_id</c>.
    /// Its arrays are a batch's keys, ends and times, never as long as the data, so it needs no
    /// <see cref="ArrayFilterPlans"/>. Elsewhere it reads every candidate and picks them out by
    /// <see cref="KeyedOrEnding"/>.
    /// </remarks>
    public async Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default)
    {
        if (originalIds.Count == 0 && endingAt.Count == 0 && firstSuspensionAfter.Count == 0)
            return [];

        DateTime? first = endingAt.Count == 0 ? null : endingAt.Min();
        DateTime? last = endingAt.Count == 0 ? null : endingAt.Max();
        DateTime? from = endingAt.Concat(firstSuspensionAfter).Select(t => (DateTime?)t).Min();
        var keys = LegacyIdCase.LookupForms(originalIds);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if (!db.Database.IsNpgsql())
        {
            var candidates = await FoldRows(db, category)
                .Where(s => (s.LegacyId != null && keys.Contains(s.LegacyId)) || s.StartTimestamp >= from)
                .ToListAsync(cancellationToken);
            var superseders = await db.SupersedersAsync(candidates, cancellationToken);
            return [.. KeyedOrEnding(candidates, superseders, keys, endingAt, firstSuspensionAfter)
                .Select(StateSpanMapper.ToDomainModel)];
        }

        var ends = endingAt.Distinct().ToArray();
        var after = firstSuspensionAfter.Distinct().ToArray();
        var tenant = db.TenantId;
        var categoryName = category.ToString();
        var chain = db.StateSpans.FromSql(LiveRows.Apply(tenant, $"""
            SELECT * FROM state_spans WHERE id IN (
                WITH RECURSIVE seed AS (
                    SELECT s.id, s.start_timestamp FROM state_spans s
                    WHERE LIVE_ROWS(s) AND s.category = {categoryName}
                      AND (s.original_id = ANY({keys})
                        OR (s.end_timestamp = ANY({ends})
                          AND s.start_timestamp >= {first}::timestamptz AND s.start_timestamp <= {last}::timestamptz))
                    UNION
                    SELECT f.id, f.start_timestamp FROM unnest({after}::timestamptz[]) a(at)
                    CROSS JOIN LATERAL (
                        SELECT s.id, s.start_timestamp FROM state_spans s
                        WHERE LIVE_ROWS(s) AND NOT s.is_duplicate
                          AND s.start_timestamp > a.at AND s.category = {categoryName} AND lower(s.state) = {PumpModeLines.Suspended}
                        ORDER BY s.start_timestamp, s.id
                        LIMIT 1) f),
                chain AS (
                    SELECT id, start_timestamp FROM seed
                    UNION
                    SELECT s.id, s.start_timestamp FROM chain c
                    JOIN state_spans x ON x.tenant_id = {tenant} AND x.start_timestamp = c.start_timestamp
                    JOIN state_spans s ON LIVE_ROWS(s) AND s.superseded_by_id = x.id AND s.end_timestamp = c.start_timestamp
                    WHERE s.category = {categoryName}
                      AND s.start_timestamp >= {from}::timestamptz)
                SELECT id FROM chain)
            """,
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            "s"));
        var rows = await FoldRows(db, category, chain).ToListAsync(cancellationToken);
        return [.. rows.Select(StateSpanMapper.ToDomainModel)];
    }

    /// <summary>
    /// The live spans of <paramref name="category"/> a fold reads, those <see cref="ReadVisibilityFilter"/> hides
    /// included. A duplicate-flagged span still holds its original id in <c>ix_state_spans_tenant_legacy_id</c>
    /// and is still the span its observation folded into, so a fold that could not see it would key another
    /// span with that id, or open a second span for an observation already folded.
    /// </summary>
    private static IQueryable<StateSpanEntity> FoldRows(
        NocturneDbContext db, StateSpanCategory category, IQueryable<StateSpanEntity>? rows = null)
    {
        var name = category.ToString();
        return (rows ?? db.StateSpans).AsNoTracking().Where(s => s.Category == name);
    }

    /// <summary>
    /// The spans of <paramref name="spans"/> that <see cref="GetStateSpansKeyedOrEndingAsync"/> reads, from
    /// the live spans of its category: the keyed and ending ones, the first suspension after each time asked
    /// that is not duplicate-flagged, and in turn each one the store ended where one of those starts
    /// (<see cref="StateSpanSupersessionExtensions.SupersededEnd(StateSpanEntity, IReadOnlyDictionary{Guid, StateSpanEntity})"/>).
    /// </summary>
    /// <param name="spans">The live spans of the category.</param>
    /// <param name="superseders">The spans those name, deleted or not, by id.</param>
    /// <param name="originalIds">The keys asked.</param>
    /// <param name="endingAt">The ends asked.</param>
    /// <param name="firstSuspensionAfter">The times after each of which the first suspension is asked.</param>
    internal static List<StateSpanEntity> KeyedOrEnding(
        IReadOnlyCollection<StateSpanEntity> spans, IReadOnlyDictionary<Guid, StateSpanEntity> superseders,
        IReadOnlyCollection<string> originalIds, IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter)
    {
        DateTime? first = endingAt.Count == 0 ? null : endingAt.Min();
        DateTime? last = endingAt.Count == 0 ? null : endingAt.Max();
        DateTime? from = endingAt.Concat(firstSuspensionAfter).Select(t => (DateTime?)t).Min();
        var suspensions = spans.Where(s => !s.IsDuplicate && PumpModeLines.IsSuspension(s.State))
            .OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id)
            .ToList();
        var read = spans
            .Where(s => (s.LegacyId is { } key && originalIds.Contains(key))
                || (s.EndTimestamp is { } end && endingAt.Contains(end) && s.StartTimestamp >= first && s.StartTimestamp <= last))
            .Concat(firstSuspensionAfter.Select(at => suspensions.FirstOrDefault(s => s.StartTimestamp > at)).OfType<StateSpanEntity>())
            .Distinct()
            .ToList();
        for (var i = 0; i < read.Count; i++)
        {
            var start = read[i].StartTimestamp;
            read.AddRange(spans.Where(s => StateSpanSupersessionExtensions.SupersededEnd(s, superseders) == start
                && s.StartTimestamp >= from && !read.Contains(s)));
        }

        return read;
    }

    /// <summary>
    /// Upserts <paramref name="stateSpans"/> by <c>OriginalId</c> with one save, leaving the rows a
    /// save per span in input order would: each span sees every earlier one, so a repeated
    /// <c>OriginalId</c> updates the row its first occurrence inserted, and an open span arriving behind
    /// a later one it conflicts with ends at that one's start.
    /// </summary>
    /// <remarks>
    /// Each span's end is decided against the rows as the spans before it left them
    /// (<see cref="StateSpanSupersessionExtensions.UploadedEnd"/>). Every row the batch moves, inserts or
    /// changes then settles with its neighbours (<see cref="StateSpanSupersessionExtensions.SaveUploadAsync"/>),
    /// the step the republish takes.
    /// </remarks>
    /// <param name="stateSpans">The spans to write.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="keyed">
    /// Whether the spans are a v4 client's, which <see cref="KeyedWriteOver"/> weighs against the rows their
    /// original ids name, as it does a connector publish's (<see cref="UpstreamFingerprintScope.IsConnectorPublish"/>).
    /// A Nightscout pull (<see cref="NightscoutPull"/>) is written as a v1/v3 fold is: it restates a whole site, whose
    /// records name every uploader that sent them there.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Per input span, what the upsert did with it.</returns>
    private async Task<List<StateSpanUpsert>> UpsertBatchAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        bool keyed,
        CancellationToken cancellationToken)
    {
        var guarded = (keyed || UpstreamFingerprintScope.IsConnectorPublish) && !NightscoutPull.IsUnderWay;
        if (stateSpans.Count == 0)
            return [];

        AtRecordTime(stateSpans);
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var originalIds = stateSpans
            .Select(s => s.OriginalId)
            .OfType<string>()
            .Where(id => id.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        var governingByOriginalId = await LoadGoverningSpansAsync(db, originalIds, cancellationToken);
        var hidden = await LoadHiddenGoverningSpansAsync(db, originalIds, governingByOriginalId, cancellationToken);
        // An erased span leaves no row to govern its id, only a block, which forbids re-creating it as a
        // user tombstone does (RecreationBlockStore).
        var blocked = await db.HeldKeysAsync<StateSpanEntity>(
            RecreationBlockKind.LegacyId, originalIds.Except(governingByOriginalId.Keys), cancellationToken);
        var notDeleted = governingByOriginalId.Values.Where(s => s.DeletedAt == null).ToList();
        var tracked = notDeleted.ToDictionary(s => s.Id);
        // A hidden row's superseder is hidden too, since it starts where the row ends.
        var superseders = hidden.Count == 0
            ? await db.SupersedersAsync(notDeleted, cancellationToken)
            : await db.WriteWithHistoryClampLiftedAsync(token => db.SupersedersAsync(notDeleted, token), cancellationToken);
        var moved = new HashSet<Guid>();

        var written = new List<(StateSpanEntity Row, StateSpan Sent, UpsertOutcome? Outcome, bool Held)>(stateSpans.Count);
        var inserted = new List<StateSpanEntity>();
        var vacated = new List<StateSpan>();
        foreach (var stateSpan in stateSpans)
        {
            var hasOriginalId = !string.IsNullOrEmpty(stateSpan.OriginalId);
            if (hasOriginalId && governingByOriginalId.TryGetValue(stateSpan.OriginalId!, out var governing))
            {
                if (governing.DeletedAt != null)
                {
                    written.Add((governing, stateSpan, null, false));
                    continue;
                }

                var write = guarded ? KeyedWriteOver(governing, stateSpan) : KeyedWrite.Whole;
                if (write == KeyedWrite.Nothing)
                {
                    _logger.LogWarning(
                        "State span {LegacyId} from {Source} was not written: row {RowId} of {StoredSource} holds its legacy id",
                        stateSpan.OriginalId, stateSpan.Source, governing.Id, governing.Source);
                    _held?.AddHeldByAnotherSource(1);
                    written.Add((governing, stateSpan, null, true));
                    continue;
                }

                var sent = write == KeyedWrite.TimesAndState ? TimesAndStateOf(governing, stateSpan) : stateSpan;
                if (tracked.ContainsKey(governing.Id)
                    && StateSpanSuccession.ExclusiveCategories.Contains(governing.Category)
                    && (governing.StartTimestamp != sent.StartTimestamp
                        || governing.Category != sent.Category.ToString()))
                    moved.Add(governing.Id);

                var by = governing.SupersededById;
                var storedSuperseder = by is { } named ? superseders.GetValueOrDefault(named) : null;
                var supersededEnd = StateSpanSupersessionExtensions.SupersededEnd(governing, storedSuperseder);
                var endedNothing = StateSpanSuccession.EndsNothing(governing);
                vacated.AddRange(VacatedBy(governing, sent.Category));
                if (write == KeyedWrite.TimesAndState)
                {
                    governing.State = sent.State ?? string.Empty;
                    governing.StartTimestamp = sent.StartTimestamp;
                }
                else
                    governing.UpsertKeepingSyncKey(() => StateSpanMapper.UpdateEntity(governing, sent));

                (governing.EndTimestamp, governing.SupersededById) = StateSpanSupersessionExtensions.UploadedEnd(
                    governing, sent, supersededEnd,
                    by is { } pointer ? tracked.GetValueOrDefault(pointer) ?? storedSuperseder : null);
                if (tracked.ContainsKey(governing.Id) && !endedNothing && StateSpanSuccession.EndsNothing(governing))
                    moved.Add(governing.Id);

                var entry = db.Entry(governing);
                entry.DetectChanges();
                written.Add((governing, sent, entry.State == EntityState.Added ? UpsertOutcome.Created
                    : NocturneDbContext.WritesNothing(entry) && !hidden.Contains(governing) ? UpsertOutcome.Unchanged
                    : UpsertOutcome.Updated, false));
                continue;
            }

            var entity = StateSpanMapper.ToEntity(stateSpan);
            if (hasOriginalId && blocked.Contains(stateSpan.OriginalId!))
            {
                written.Add((entity, stateSpan, null, false));
                continue;
            }

            db.StateSpans.Add(entity);
            inserted.Add(entity);
            written.Add((entity, stateSpan, UpsertOutcome.Created, false));
            if (hasOriginalId)
                governingByOriginalId[stateSpan.OriginalId!] = entity;
        }

        async Task<int> SaveAsync(CancellationToken token) => hidden.Count == 0
            ? await db.SaveChangesAsync(token)
            : await db.WriteWithHistoryClampLiftedAsync(db.SaveChangesAsync, token);

        await db.SaveUploadAsync(
            moved,
            written.Where(w => w.Outcome is UpsertOutcome.Created or UpsertOutcome.Updated).Select(w => w.Row),
            SaveAsync,
            cancellationToken);

        IReadOnlyList<StateSpanUpsert> committed =
            [.. written.Select(w => new StateSpanUpsert(AnswerFor(w.Row, w.Sent, hidden), w.Outcome, w.Held))];
        await PublishCommittedAsync(
            RecordsChanged.Of<StateSpan>(
                origin,
                created: [.. committed.Where(u => u.Outcome == UpsertOutcome.Created).Select(u => u.Span)],
                updated: [.. committed.Where(u => u.Outcome == UpsertOutcome.Updated).Select(u => u.Span)],
                deleted: vacated),
            committed);

        if (inserted.Count > 0)
        {
            try
            {
                await _linker.DeduplicateBatchAsync(
                    RecordType.StateSpan, LinkedRecordTypes.InputsOf(RecordType.StateSpan, inserted), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to deduplicate {Type} batch of {Count}", "StateSpan", inserted.Count);
            }
            catch (OperationCanceledException ex)
            {
                CommittedWrite.Attach(ex, committed);
                throw;
            }

            await PublishCommittedAsync(RecordsChanged.Of<StateSpan>(origin), committed);
        }

        return [.. committed];
    }

    /// <summary>
    /// Publishes <paramref name="change"/> after a commit, carrying <paramref name="committed"/> on what it
    /// throws (<see cref="CommittedWrite"/>).
    /// </summary>
    private async Task PublishCommittedAsync<TResult>(RecordsChanged change, TResult committed) where TResult : class
    {
        try
        {
            await PublishAsync(change);
        }
        catch (Exception ex)
        {
            CommittedWrite.Attach(ex, committed);
            throw;
        }
    }

    /// <summary>
    /// The row that governs each <c>OriginalId</c> in the batch, per
    /// <see cref="SoftDeleteDedupExtensions.GoverningRow{TEntity}"/>: the live row, tracked so the batch
    /// can update it, or else the latest user tombstone that forbids re-creating it, per
    /// <see cref="SoftDeleteDedupExtensions.WhereBlocksSpanRecreation"/>. The unique legacy-id index
    /// allows one live row per id, whatever its category.
    /// </summary>
    private static async Task<Dictionary<string, StateSpanEntity>> LoadGoverningSpansAsync(
        NocturneDbContext db,
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken)
    {
        if (originalIds.Count == 0)
            return new Dictionary<string, StateSpanEntity>(StringComparer.Ordinal);

        var forms = LegacyIdCase.LookupForms(originalIds);
        var governing = FirstArrivedByKey(await db.StateSpans
            .Where(s => s.LegacyId != null && forms.Contains(s.LegacyId))
            .ToListAsync(cancellationToken));

        var unheld = forms.Where(form => !governing.ContainsKey(LegacyIdCase.Stored(form)!)).ToList();
        if (unheld.Count == 0)
            return governing;

        foreach (var tombstone in (await db.UserTombstones<StateSpanEntity>()
                     .WhereCategoryIsCurrent()
                     .Where(s => s.LegacyId != null && unheld.Contains(s.LegacyId))
                     .ToListAsync(cancellationToken))
                 .GroupBy(s => s.LegacyId!)
                 .Select(g => g.MaxBy(s => s.DeletedAt)!))
        {
            governing[tombstone.LegacyId!] = tombstone;
        }

        return governing;
    }

    /// <summary>What a keyed write of a span may write onto the live row its original id names.</summary>
    private enum KeyedWrite
    {
        /// <summary>Every field the span carries, as an upload writes them.</summary>
        Whole,

        /// <summary>The span's start, end and state, into the category and metadata the row keeps.</summary>
        TimesAndState,

        /// <summary>Nothing: the row is another writer's.</summary>
        Nothing,
    }

    /// <summary>
    /// What a v4 client's or a connector's span may write onto <paramref name="row"/>, the live row its original
    /// id names. A row it may claim (<see cref="StoredDataSourceExtensions.UpsertClaims"/>) it writes whole. A row
    /// of its own source in another category was moved there by a person, who owns the category and the
    /// metadata that goes with it, so the span writes its times and state alone. A row of another source is not
    /// its to write. A v1 or v3 upload's fold writes the row whole, as Nightscout does.
    /// </summary>
    private static KeyedWrite KeyedWriteOver(StateSpanEntity row, StateSpan span) =>
        StoredDataSourceExtensions.UpsertClaims(row.Source, span.Source) ? KeyedWrite.Whole
        : row.Source != span.Source ? KeyedWrite.Nothing
        : row.Category != span.Category.ToString() ? KeyedWrite.TimesAndState
        : KeyedWrite.Whole;

    /// <summary><paramref name="row"/> as <see cref="KeyedWrite.TimesAndState"/> leaves it once <paramref name="span"/> is written.</summary>
    private static StateSpan TimesAndStateOf(StateSpanEntity row, StateSpan span)
    {
        var written = StateSpanMapper.ToDomainModel(row);
        written.State = span.State;
        written.StartTimestamp = span.StartTimestamp;
        written.EndTimestamp = span.EndTimestamp;
        return written;
    }

    /// <summary>
    /// Each of <paramref name="spans"/> by its original id. Two live spans read under one key hold one uuid in
    /// two cases, which the legacy id backfill job resolves to the one that arrived first, so that one is kept.
    /// </summary>
    private static Dictionary<string, StateSpanEntity> FirstArrivedByKey(IEnumerable<StateSpanEntity> spans)
    {
        var byKey = new Dictionary<string, StateSpanEntity>(StringComparer.Ordinal);
        foreach (var span in spans.OrderBy(s => s.SysCreatedAt).ThenBy(s => s.Id))
            byKey.TryAdd(span.LegacyId!, span);
        return byKey;
    }

    /// <summary>
    /// The governing rows of the ids <paramref name="governing"/> lacks that a history-clamped writer cannot
    /// see, added to <paramref name="governing"/>. The unique legacy-id index spans the whole tenant, so an
    /// insert beside one fails with 23505 however the clamp reads. The writer's span overwrites the row, and
    /// the answer is built from the span as sent (<see cref="AnswerFor"/>) and is never
    /// <see cref="UpsertOutcome.Unchanged"/>, which would tell the writer its guess equals a row it cannot read.
    /// </summary>
    private static async Task<HashSet<StateSpanEntity>> LoadHiddenGoverningSpansAsync(
        NocturneDbContext db,
        HashSet<string> originalIds,
        Dictionary<string, StateSpanEntity> governing,
        CancellationToken cancellationToken)
    {
        var hidden = new HashSet<StateSpanEntity>(ReferenceEqualityComparer.Instance);
        if (!db.HistoryClamped)
            return hidden;

        var unseen = originalIds.Except(governing.Keys).ToList();
        if (unseen.Count == 0)
            return hidden;

        var held = await db.WriteWithHistoryClampLiftedAsync(
            token => LoadGoverningSpansAsync(db, unseen, token), cancellationToken);
        foreach (var (id, row) in held)
        {
            governing[id] = row;
            hidden.Add(row);
        }

        return hidden;
    }

    /// <summary>
    /// What an upsert answers for <paramref name="row"/>: the stored row, or for one the clamp hides the span
    /// <paramref name="sent"/> as it was sent, since the row's own supersession, end and timestamps are not
    /// the writer's to read.
    /// </summary>
    private static StateSpan AnswerFor(StateSpanEntity row, StateSpan sent, HashSet<StateSpanEntity> hidden) =>
        hidden.Contains(row)
            ? StateSpanMapper.ToDomainModel(StateSpanMapper.ToEntity(sent))
            : StateSpanMapper.ToDomainModel(row);

    /// <summary>
    /// Update an existing state span
    /// </summary>
    /// <param name="id">The unique identifier of the span to update.</param>
    /// <param name="stateSpan">The updated state span data.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated state span, or null if not found.</returns>
    public Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => EditByIdAsync(id, stateSpan, spans => spans, keepRecordId: false, origin, cancellationToken);

    /// <summary>
    /// The span of <paramref name="spans"/> whose record id is <paramref name="id"/>, or else whose row id is.
    /// </summary>
    private static async Task<StateSpanEntity?> FindByIdAsync(
        IQueryable<StateSpanEntity> spans,
        string id,
        CancellationToken cancellationToken)
    {
        var forms = LegacyIdCase.LookupForms(id);
        var entity = await spans.FirstOrDefaultAsync(s => s.LegacyId != null && forms.Contains(s.LegacyId), cancellationToken);
        if (entity == null && Guid.TryParse(id, out var guidId))
            entity = await spans.FirstOrDefaultAsync(s => s.Id == guidId, cancellationToken);
        return entity;
    }

    /// <summary>
    /// Edits the span of <paramref name="scope"/> addressed by <paramref name="id"/>, its record id or else its
    /// row id, and saves it as an upload does (<see cref="StateSpanSupersessionExtensions.SaveUploadAsync"/>),
    /// so an edit that ends it also ends its open duplicate copies.
    /// </summary>
    /// <param name="id">The span's record id or row id.</param>
    /// <param name="stateSpan">The edited span.</param>
    /// <param name="scope">The spans the edit may address.</param>
    /// <param name="keepRecordId">
    /// Keeps the stored <see cref="StateSpanEntity.LegacyId"/>, the key a resync matches, where the payload
    /// carries no record id (V4) or only the id it was addressed by (V1). The stored
    /// <see cref="StateSpanEntity.Source"/> is kept either way (<see cref="StoredDataSourceExtensions"/>).
    /// </param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The edited span, or null if none of <paramref name="scope"/> has the id.</returns>
    private async Task<StateSpan?> EditByIdAsync(
        string id,
        StateSpan stateSpan,
        Func<IQueryable<StateSpanEntity>, IQueryable<StateSpanEntity>> scope,
        bool keepRecordId,
        WriteOrigin origin,
        CancellationToken cancellationToken)
    {
        AtRecordTime([stateSpan]);
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(scope(db.StateSpans), id, cancellationToken);
        if (entity == null)
            return null;

        var legacyId = entity.LegacyId;
        var vacated = VacatedBy(entity, stateSpan.Category);
        entity.EditKeepingSyncKey(() => StateSpanMapper.UpdateEntity(entity, stateSpan));
        TakeEditedEnd(entity, stateSpan);
        if (keepRecordId)
            entity.LegacyId = legacyId;
        var changed = ChangedOf(db, [entity]);
        await db.SaveUploadAsync([], [], db.SaveChangesAsync, cancellationToken);
        var edited = StateSpanMapper.ToDomainModel(entity);
        await PublishAsync(origin, updated: [.. changed.Select(_ => edited)], deleted: vacated);
        return edited;
    }

    /// <summary>
    /// Cuts the times of spans about to be compared with stored rows as the store keeps a record time
    /// (<see cref="RecordTime.AtMillisecond"/>), so a span sent again reads as unmoved and an end sent again
    /// as the one stored.
    /// </summary>
    private static void AtRecordTime(IEnumerable<StateSpan> spans)
    {
        foreach (var span in spans)
        {
            span.StartTimestamp = RecordTime.AtMillisecond(span.StartTimestamp);
            span.EndTimestamp = span.EndTimestamp is { } end ? RecordTime.AtMillisecond(end) : null;
        }
    }

    /// <summary>
    /// The end an edit of one span by its id leaves it. A new end is the editor's, which wins over
    /// supersession and so drops <see cref="StateSpanEntity.SupersededById"/>. An edit that sends the
    /// stored end, or none, leaves a superseded end where supersession put it.
    /// </summary>
    private static void TakeEditedEnd(StateSpanEntity entity, StateSpan edited)
    {
        if (edited.EndTimestamp is { } end && end != entity.EndTimestamp)
            (entity.EndTimestamp, entity.SupersededById) = (end, null);
        else if (entity.SupersededById is null)
            entity.EndTimestamp = edited.EndTimestamp;
    }

    /// <summary>
    /// Delete a state span
    /// </summary>
    /// <param name="id">The unique identifier of the span to delete.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The spans deleted, the requested one first, with the other copies in its duplicate group.</returns>
    public async Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(db.StateSpans, id, cancellationToken);

        return entity == null ? [] : await SoftDeleteWithCopiesAsync(db, entity, origin, cancellationToken);
    }

    private async Task<IReadOnlyList<StateSpan>> SoftDeleteWithCopiesAsync(
        NocturneDbContext db, StateSpanEntity entity, WriteOrigin origin, CancellationToken cancellationToken)
    {
        var deleted = await db.ExecuteInTransactionAsync<IReadOnlyList<StateSpan>>(async token =>
        {
            var (saved, copies, copyIds, _) = await DuplicateGroupPrimaries.SoftDeleteAsync(
                db, entity, RecordType.StateSpan, token);
            if (saved == 0)
                return [];

            await db.ReopenSupersededAsync([entity.Id, .. copyIds], StateSpanSupersessionExtensions.ReleaseCause.Deleted, token);
            return [StateSpanMapper.ToDomainModel(entity), .. copies.Select(StateSpanMapper.ToDomainModel)];
        }, ct: cancellationToken);
        if (deleted.Count > 0)
            await PublishAsync(origin, deleted: deleted);
        return deleted;
    }

    /// <inheritdoc />
    public async Task<CutShortPumpModeSpan?> GetFirstCutShortPumpSuspensionAsync(
        TimeSpan aheadBy,
        CancellationToken cancellationToken = default)
    {
        const string category = nameof(StateSpanCategory.PumpMode);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var spans = db.StateSpans.AsNoTracking().Where(s => s.Category == category)
            .Where(StateSpanSuccession.OnLine(PumpModeLine.Suspension));
        return await spans
            .Join(spans, s => s.SupersededById, by => (Guid?)by.Id, (s, by) => new { Span = s, By = by })
            .Where(p => (p.Span.LegacyId!.StartsWith(PumpSuspensionSpanKeys.StatusPrefix)
                    || p.Span.LegacyId!.StartsWith(PumpSuspensionSpanKeys.TreatmentPrefix))
                && p.Span.EndTimestamp == p.By.StartTimestamp
                && (p.By.EndTimestamp == p.By.StartTimestamp || p.By.StartTimestamp > p.By.CreatedAt + aheadBy))
            .OrderBy(p => p.Span.StartTimestamp)
            .ThenBy(p => p.Span.Id)
            .Select(p => new CutShortPumpModeSpan(p.Span.Id, p.Span.StartTimestamp, p.By.Id))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// In the suspensions' order by start then id, a span overlaps one before it when it starts before the
    /// latest end before it, and one after it when the next starts before it ends, so one ordered pass finds
    /// every span in an overlap.
    /// </remarks>
    public async Task<OverlappingPumpSuspension?> GetFirstOverlappingPumpSuspensionAsync(
        CancellationToken cancellationToken = default)
    {
        const string category = nameof(StateSpanCategory.PumpMode);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var tenant = db.TenantId;
        var overlapping = db.StateSpans.FromSql(LiveRows.Apply(tenant, $"""
            SELECT * FROM state_spans WHERE id IN (
                SELECT id FROM (
                    SELECT s.id, s.start_timestamp, s.end_timestamp,
                        max(coalesce(s.end_timestamp, 'infinity')) OVER (
                            ORDER BY s.start_timestamp, s.id ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS reached,
                        lead(s.start_timestamp) OVER (ORDER BY s.start_timestamp, s.id) AS next_start
                    FROM state_spans s
                    WHERE LIVE_ROWS(s) AND s.category = {category}
                      AND NOT s.is_duplicate AND lower(s.state) = {PumpModeLines.Suspended}
                      AND (s.end_timestamp IS NULL OR s.end_timestamp > s.start_timestamp)) line
                WHERE line.start_timestamp < line.reached
                   OR line.next_start < coalesce(line.end_timestamp, 'infinity'))
            """,
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            "s"));
        return await PumpSuspensions(overlapping.AsNoTracking())
            .OrderBy(s => s.StartTimestamp)
            .ThenBy(s => s.Id)
            .Select(s => new OverlappingPumpSuspension(s.Id, s.StartTimestamp))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<CutTreatmentOverridePage> RestoreCutTreatmentOverridesAsync(
        Guid after,
        int pageSize,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var page = await TreatmentOverrides(db.StateSpans.AsNoTracking())
            .Where(s => s.Id > after)
            .OrderBy(s => s.Id)
            .Take(pageSize)
            .ToListAsync(cancellationToken);
        if (page.Count == 0)
            return new CutTreatmentOverridePage(null, 0, 0);

        var cut = page
            .Where(s => s.SupersededById == null && s.EndTimestamp is not null)
            .Select(s => (Span: s, Declared: DeclaredOverrideEnd(s)))
            .Where(s => s.Declared > s.Span.EndTimestamp)
            .ToList();
        var statusTimes = await DeviceStatusTimesAsync(
            db, [.. cut.Select(s => s.Span.EndTimestamp!.Value).Distinct()], cancellationToken);

        var targets = new Dictionary<Guid, (DateTime? Was, DateTime End)>();
        foreach (var (span, declared) in cut.Where(s => statusTimes.Contains(s.Span.EndTimestamp!.Value)))
        {
            var next = await TreatmentOverrides(db.StateSpans.AsNoTracking())
                .Where(s => s.StartTimestamp > span.StartTimestamp && s.StartTimestamp < declared)
                .MinAsync(s => (DateTime?)s.StartTimestamp, cancellationToken);
            var end = next ?? declared!.Value;
            if (end > span.EndTimestamp)
                targets[span.Id] = (span.EndTimestamp, end);
        }

        var unproven = cut.Count(s => !statusTimes.Contains(s.Span.EndTimestamp!.Value));
        if (targets.Count == 0)
            return new CutTreatmentOverridePage(page[^1].Id, 0, unproven);

        Guid[] ids = [.. targets.Keys];
        var restored = await db.ExecuteInTransactionAsync(
            async token =>
            {
                var locked = await db.StateSpans
                    .FromSql($"SELECT * FROM state_spans WHERE id = ANY ({ids}) FOR UPDATE")
                    .ToListAsync(token);
                List<StateSpanEntity> written = [];
                foreach (var span in locked.Where(s => s.SupersededById == null
                             && s.EndTimestamp == targets[s.Id].Was
                             && DeclaredOverrideEnd(s) >= targets[s.Id].End))
                {
                    span.EndTimestamp = targets[span.Id].End;
                    written.Add(span);
                }

                await db.SaveChangesAsync(token);
                return (IReadOnlyList<StateSpan>)[.. written.Select(StateSpanMapper.ToDomainModel)];
            },
            detachBeforeEachAttempt: _ => true,
            ct: cancellationToken);
        if (restored.Count > 0)
            await PublishAsync(origin, updated: restored);
        return new CutTreatmentOverridePage(page[^1].Id, restored.Count, unproven);
    }

    /// <summary>The <see cref="StateSpanCategory.Override"/> spans of <paramref name="spans"/> from a "Temporary Override" treatment.</summary>
    private static IQueryable<StateSpanEntity> TreatmentOverrides(IQueryable<StateSpanEntity> spans)
    {
        const string category = nameof(StateSpanCategory.Override);
        return spans.Where(s => s.Category == category
            && EF.Functions.JsonContains(s.MetadataJson!, StateSpanMetadataExtensions.TreatmentsCollectionJson));
    }

    /// <summary>
    /// The end the treatment decomposer gives an override span from its uploaded duration, or null for an
    /// indefinite one (no duration, or zero).
    /// </summary>
    private static DateTime? DeclaredOverrideEnd(StateSpanEntity span) =>
        span.MetadataJson is { } json
        && JsonNode.Parse(json)?[StateSpanMetadataExtensions.UploadedDurationKey] is JsonValue duration
        && duration.TryGetValue<double>(out var minutes)
        && minutes > 0
            ? RecordTime.AtMillisecond(span.StartTimestamp.AddMilliseconds((long)(minutes * 60 * 1000)))
            : null;

    /// <summary>The ones of <paramref name="times"/> that a stored device status is dated at.</summary>
    private static async Task<HashSet<DateTime>> DeviceStatusTimesAsync(
        NocturneDbContext db, DateTime[] times, CancellationToken ct)
    {
        if (times.Length == 0)
            return [];

        var found = await db.ApsSnapshots.Where(r => times.Contains(r.Timestamp)).Select(r => r.Timestamp)
            .Concat(db.PumpSnapshots.Where(r => times.Contains(r.Timestamp)).Select(r => r.Timestamp))
            .Concat(db.UploaderSnapshots.Where(r => times.Contains(r.Timestamp)).Select(r => r.Timestamp))
            .Concat(db.DeviceStatusExtras.Where(r => times.Contains(r.Timestamp)).Select(r => r.Timestamp))
            .Distinct()
            .ToListAsync(ct);
        return [.. found];
    }

    /// <inheritdoc />
    public async Task<DateTime> GetPumpModeWindowStartAsync(
        DateTime from, PumpFoldSpans spans = PumpFoldSpans.Suspensions, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var start = from;
        while (await Refolded(db.StateSpans.AsNoTracking(), spans)
                   .Where(s => s.StartTimestamp < start
                       && (s.EndTimestamp == null || s.EndTimestamp > start
                           || (s.EndTimestamp == start && !s.LegacyId!.StartsWith(PumpModeSpanKeys.Prefix))))
                   .MinAsync(s => (DateTime?)s.StartTimestamp, cancellationToken) is { } earlier)
            start = earlier;
        return start;
    }

    /// <inheritdoc />
    public async Task<int> ResetPumpModeSpansAsync(
        DateTime from, WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        IReadOnlyList<StateSpan> announced = [];
        var deleted = await db.ExecuteInTransactionAsync(async token =>
        {
            var rebuilt = await KeyedToRecordsFrom(db, from, spans).AsNoTracking()
                .Select(s => s.Id).ToArrayAsync(token);
            if (rebuilt.Length == 0)
                return 0;

            await db.PlanForEachArrayAsync(rebuilt.Length, token);
            // First, so the delete's own release, which would end them at a deleted span's own end, finds none.
            await db.ReopenSupersededAsync(rebuilt, StateSpanSupersessionExtensions.ReleaseCause.Rewritten, token);
            var rows = await db.StateSpans.AsNoTracking().Where(s => rebuilt.Contains(s.Id))
                .Take(AuditedBulkDeleteExtensions.BroadcastMaterializationCap + 1).ToListAsync(token);
            var count = await db.AuditedSoftDeleteAsync(
                db.StateSpans.Where(s => rebuilt.Contains(s.Id)), auditContext: null,
                spans == PumpFoldSpans.Suspensions ? "pump-suspension-rebuild" : "pump-mode-span-rebuild", ct: token);
            announced = rows.Count > AuditedBulkDeleteExtensions.BroadcastMaterializationCap
                ? []
                : [.. rows.Select(StateSpanMapper.ToDomainModel)];
            return count;
        }, ct: cancellationToken);
        if (deleted > 0)
            await PublishAsync(origin, deleted: announced);
        return deleted;
    }

    /// <inheritdoc />
    public async Task<int> CarryPumpModeSpansAsync(
        IReadOnlyDictionary<string, DateTime> opened,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default)
    {
        string[] keys = [.. opened.Keys.Where(k =>
            k.StartsWith(PumpSuspensionSpanKeys.StatusPrefix, StringComparison.Ordinal)
            || k.StartsWith(PumpSuspensionSpanKeys.TreatmentPrefix, StringComparison.Ordinal)
            || (spans == PumpFoldSpans.SuspensionsAndLoopModes && k.StartsWith(PumpModeSpanKeys.Prefix, StringComparison.Ordinal)))];
        if (keys.Length == 0)
            return 0;

        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var carried = await db.ExecuteInTransactionAsync(async token =>
        {
            var keyOf = KeysByForm(keys);
            string[] forms = [.. keyOf.Keys];
            await db.PlanForEachArrayAsync(forms.Length, token);
            var refolded = await Refolded(db.StateSpans, spans).Where(s => forms.Contains(s.LegacyId!)).ToListAsync(token);
            var deleted = await DeletedRowsAsync(db, keys, token);
            List<StateSpanEntity> written = [];
            foreach (var span in refolded)
            {
                var key = keyOf[span.LegacyId!];
                var arrived = opened[key];
                var metadata = deleted.TryGetValue(key, out var row)
                    ? WithMetadataOf(span.MetadataJson, row.MetadataJson)
                    : span.MetadataJson;
                if (arrived >= span.CreatedAt && metadata == span.MetadataJson)
                    continue;

                span.CreatedAt = TimeBounds.Earlier(arrived, span.CreatedAt);
                span.MetadataJson = metadata;
                written.Add(span);
            }

            if (written.Count > 0)
                await db.SaveChangesAsync(token);
            return (IReadOnlyList<StateSpan>)[.. written.Select(StateSpanMapper.ToDomainModel)];
        }, ct: cancellationToken);
        if (carried.Count > 0)
            await PublishAsync(origin, updated: carried);
        return carried.Count;
    }

    /// <inheritdoc />
    public async Task<int> KeepPumpModeSpanEndsAsync(
        DateTime from,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        bool moveWithStart = false,
        CancellationToken cancellationToken = default)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var ended = await db.ExecuteInTransactionAsync(async token =>
        {
            List<StateSpan> endedSpans = [];
            var open = await KeyedToRecordsFrom(db, from, spans).Where(s => s.EndTimestamp == null).ToListAsync(token);
            while (open.Count > 0)
            {
                string[] keys = [.. open.Select(s => s.LegacyId!)];
                await db.PlanForEachArrayAsync(keys.Length, token);
                var deleted = await DeletedRowsAsync(db, keys, token);
                var closed = new List<StateSpanEntity>();
                foreach (var span in open)
                {
                    if (!deleted.TryGetValue(span.LegacyId!, out var row) || row.End is not { } end)
                        continue;
                    if (moveWithStart)
                        end += span.StartTimestamp - row.Start;
                    if (end >= span.StartTimestamp)
                    {
                        (span.EndTimestamp, span.SupersededById) = (end, null);
                        closed.Add(span);
                    }
                }

                if (closed.Count == 0)
                    break;

                await db.SaveChangesAsync(token);
                endedSpans.AddRange(closed.Select(StateSpanMapper.ToDomainModel));
                Guid[] endingNothing = [.. closed.Where(s => StateSpanSuccession.EndsNothing(s)).Select(s => s.Id)];
                var released = await db.ReopenSupersededAsync(endingNothing, StateSpanSupersessionExtensions.ReleaseCause.Rewritten, token);
                Guid[] reopened = [.. released.Where(r => r.Value.End is null).Select(r => r.Key)];
                db.ChangeTracker.Clear();
                if (reopened.Length == 0)
                    break;

                await db.PlanForEachArrayAsync(reopened.Length, token);
                open = await Refolded(db.StateSpans, spans)
                    .Where(s => reopened.Contains(s.Id) && s.EndTimestamp == null)
                    .ToListAsync(token);
            }

            return endedSpans;
        }, ct: cancellationToken);
        if (ended.Count > 0)
            await PublishAsync(origin, updated: ended);
        return ended.Count;
    }

    /// <summary>
    /// The live <see cref="StateSpanCategory.PumpMode"/> / <see cref="PumpModeState.Suspended"/> spans the
    /// suspension folds opened (<see cref="PumpSuspensionSpanKeys"/>).
    /// </summary>
    private static IQueryable<StateSpanEntity> PumpSuspensions(IQueryable<StateSpanEntity> spans)
    {
        const string category = nameof(StateSpanCategory.PumpMode);
        return spans.Where(s => s.Category == category).Where(FoldedSuspension);
    }

    private static readonly Expression<Func<StateSpanEntity, bool>> FoldedSuspension = ObservationWindow.Combine(
        Expression.AndAlso,
        StateSpanSuccession.OnLine(PumpModeLine.Suspension),
        s => s.LegacyId!.StartsWith(PumpSuspensionSpanKeys.StatusPrefix)
            || s.LegacyId!.StartsWith(PumpSuspensionSpanKeys.TreatmentPrefix))!;

    private static readonly Expression<Func<StateSpanEntity, bool>> FoldedSuspensionOrMode = ObservationWindow.Combine(
        Expression.OrElse, FoldedSuspension, s => s.LegacyId!.StartsWith(PumpModeSpanKeys.Prefix))!;

    /// <summary>
    /// The live <see cref="PumpSuspensions"/>, with the live spans the loop-mode fold opened
    /// (<see cref="PumpModeSpanKeys"/>) when <paramref name="which"/> takes them.
    /// </summary>
    private static IQueryable<StateSpanEntity> Refolded(IQueryable<StateSpanEntity> spans, PumpFoldSpans which)
    {
        if (which == PumpFoldSpans.Suspensions)
            return PumpSuspensions(spans);

        const string category = nameof(StateSpanCategory.PumpMode);
        return spans.Where(s => s.Category == category).Where(FoldedSuspensionOrMode);
    }

    /// <summary>
    /// The <see cref="Refolded"/> spans opened for a record dated from <paramref name="from"/> on: a pump
    /// snapshot, or the device event of a Pump Suspend a treatment was decomposed into.
    /// </summary>
    private static IQueryable<StateSpanEntity> KeyedToRecordsFrom(NocturneDbContext db, DateTime from, PumpFoldSpans which)
    {
        const string suspend = nameof(DeviceEventType.PumpSuspend);
        var snapshots = db.PumpSnapshots.Where(p => p.Timestamp >= from);
        var statuses = snapshots.Select(p => PumpSuspensionSpanKeys.StatusPrefix + p.Id.ToString());
        var suspends = db.DeviceEvents
            .Where(e => e.Timestamp >= from && e.EventType == suspend && e.CorrelationId != null && e.LegacyId != null);
        var treatments = suspends.Select(e => PumpSuspensionSpanKeys.TreatmentPrefix + e.LegacyId);
        // Either side may not be lower-cased yet; in memory, PumpSuspensionSpanKeys.LookupForms.
        var uuids = suspends.Where(e => Regex.IsMatch(e.LegacyId!, LegacyIdCase.UuidShapedPattern));
        var lowerUuids = uuids.Select(e => PumpSuspensionSpanKeys.TreatmentPrefix + e.LegacyId!.ToLower());
        var upperUuids = uuids.Select(e => PumpSuspensionSpanKeys.TreatmentPrefix + e.LegacyId!.ToUpper());
        if (which == PumpFoldSpans.Suspensions)
        {
            return Refolded(db.StateSpans, which)
                .Where(s => statuses.Contains(s.LegacyId!) || treatments.Contains(s.LegacyId!)
                    || lowerUuids.Contains(s.LegacyId!) || upperUuids.Contains(s.LegacyId!));
        }

        var modes = snapshots.Select(p => PumpModeSpanKeys.Prefix + p.Id.ToString());
        return Refolded(db.StateSpans, which)
            .Where(s => statuses.Contains(s.LegacyId!) || treatments.Contains(s.LegacyId!)
                || lowerUuids.Contains(s.LegacyId!) || upperUuids.Contains(s.LegacyId!) || modes.Contains(s.LegacyId!));
    }

    /// <summary>The start, end and metadata of the latest row the system deleted under each of <paramref name="keys"/>.</summary>
    private static async Task<Dictionary<string, (DateTime Start, DateTime? End, string? MetadataJson)>> DeletedRowsAsync(
        NocturneDbContext db, string[] keys, CancellationToken ct)
    {
        var keyOf = KeysByForm(keys);
        string[] forms = [.. keyOf.Keys];
        return (await db.StateSpans.IncludingDeleted().AsNoTracking()
                .Where(s => s.DeletedAt != null
                    && !EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty)
                    && forms.Contains(s.LegacyId!))
                .Select(s => new { s.LegacyId, s.DeletedAt, s.StartTimestamp, s.EndTimestamp, s.MetadataJson })
                .ToListAsync(ct))
            .GroupBy(s => keyOf[s.LegacyId!], StringComparer.Ordinal)
            .Select(g => (g.Key, Row: g.MaxBy(s => s.DeletedAt)!))
            .ToDictionary(p => p.Key, p => (p.Row.StartTimestamp, p.Row.EndTimestamp, p.Row.MetadataJson), StringComparer.Ordinal);
    }

    /// <summary>Each of <paramref name="keys"/> under every form a span of it may be held under (<see cref="PumpSuspensionSpanKeys.LookupForms"/>).</summary>
    private static Dictionary<string, string> KeysByForm(IEnumerable<string> keys)
    {
        var keyOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            foreach (var form in PumpSuspensionSpanKeys.LookupForms(key))
                keyOf.TryAdd(form, key);
        }

        return keyOf;
    }

    /// <summary><paramref name="metadata"/> with each key of <paramref name="carried"/> it lacks.</summary>
    private static string? WithMetadataOf(string? metadata, string? carried)
    {
        if (carried is null || JsonNode.Parse(carried) is not JsonObject from)
            return metadata;

        var merged = metadata is null ? new JsonObject() : JsonNode.Parse(metadata) as JsonObject ?? new JsonObject();
        var added = false;
        foreach (var (key, value) in from)
        {
            if (merged.ContainsKey(key))
                continue;
            merged[key] = value?.DeepClone();
            added = true;
        }

        return added ? merged.ToJsonString() : metadata;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, DeletedStateSpan>> ResolveDeletedAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var rowIds = ids.Select(id => Guid.TryParse(id, out var rowId) ? rowId : (Guid?)null).ToList();
        var forms = LegacyIdCase.LookupForms(ids);
        var deleted = await db.StateSpans.IncludingDeleted().AsNoTracking()
            .WhereCategoryIsCurrent()
            .Where(s => s.DeletedAt != null
                        && ((s.LegacyId != null && forms.Contains(s.LegacyId)) || rowIds.Contains(s.Id)))
            .Select(s => new { s.Id, s.LegacyId, s.Category, s.DeletedAt })
            .ToListAsync(cancellationToken);

        var resolved = new Dictionary<Guid, DeletedStateSpan>();
        foreach (var id in ids.Distinct())
        {
            var named = deleted.Where(s => s.LegacyId == LegacyIdCase.Stored(id)).MaxBy(s => s.DeletedAt)
                        ?? deleted.FirstOrDefault(s => Guid.TryParse(id, out var rowId) && s.Id == rowId);
            if (named is not null)
                resolved[named.Id] = new DeletedStateSpan(id, StateSpanMapper.ParseCategory(named.Category));
        }

        return resolved;
    }

    /// <inheritdoc />
    public async Task<StateSpan> RestoreAsync(
        Guid id, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var restored = StateSpanMapper.ToDomainModel(
            await db.RestoreDeletedAsync<StateSpanEntity>(id, nameof(StateSpan), cancellationToken));
        await PublishAsync(origin, created: [restored]);
        return restored;
    }

    /// <inheritdoc />
    public async Task<BulkRestoreResult<StateSpan>> BulkRestoreAsync(
        IEnumerable<Guid> ids, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var restored = (await db.RestoreDeletedAsync<StateSpanEntity>(ids, nameof(StateSpan), cancellationToken))
            .Map(StateSpanMapper.ToDomainModel);
        await PublishAsync(origin, created: restored.Restored);
        return restored;
    }

    /// <inheritdoc />
    public async Task ReplaceBySourceAsync(
        string source,
        IReadOnlyCollection<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var purged = await db.ExecuteInTransactionAsync(async ct =>
        {
            var replaced = await db.StateSpans.AsNoTracking().Where(s => s.Source == source).ToListAsync(ct);
            var count = await db.StateSpans.PurgeAsync(
                s => s.Source == source, StateSpanSupersessionExtensions.ReleaseCause.Replaced, ct);
            var written = stateSpans.Select(StateSpanMapper.ToEntity).ToList();
            db.StateSpans.AddRange(written);
            await db.SaveChangesAsync(ct);
            await db.SupersedeByArrivedAsync([.. written.Select(s => s.Id)], asGiven: true, ct);
            return (
                Purged: count,
                Vanished: (IReadOnlyList<StateSpan>)[.. replaced.Select(StateSpanMapper.ToDomainModel)],
                Created: (IReadOnlyList<StateSpan>)[.. written.Select(StateSpanMapper.ToDomainModel)]);
        }, ct: cancellationToken);
        if (purged.Purged > 0 || stateSpans.Count > 0)
            await PublishAsync(origin, created: purged.Created, deleted: purged.Vanished);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<StateSpan>> GetByCategory(
        StateSpanCategory category,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await BuildFilteredQuery(db, category, null, from, to, null, null)
            .OrderByDescending(s => s.StartTimestamp)
            .ThenByDescending(s => s.Id)
            .ToListAsync(cancellationToken);

        return [.. entities.Select(s => Served(db, s))];
    }

    /// <inheritdoc />
    public async Task<StateSpan?> GetActiveAtAsync(
        StateSpanCategory category,
        string? state,
        DateTime at,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var categoryString = category.ToString();
        var entity = await Readable(db)
            .Where(s => s.Category == categoryString && (state == null || s.State == state))
            .ActiveAt(s => s.StartTimestamp, s => s.EndTimestamp, at)
            .ExcludeDuplicates()
            .OrderByDescending(s => s.StartTimestamp)
            .FirstOrDefaultAsync(cancellationToken);
        return entity is null ? null : Served(db, entity);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> GetAllCopiesAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime? to,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var categoryString = category.ToString();
        var entities = await Readable(db)
            .Where(s => s.Category == categoryString)
            .OverlapsWindow(s => s.StartTimestamp, s => s.EndTimestamp, from, to)
            .OrderBy(s => s.StartTimestamp)
            .ToListAsync(cancellationToken);
        return [.. entities.Select(s => Served(db, s))];
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<StateSpan>> GetDataExclusionsAsync(
        DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await StatisticsExclusions.Live(Readable(db))
            .Where(s => s.StartTimestamp <= to && (s.EndTimestamp == null || s.EndTimestamp > from))
            .OrderBy(s => s.StartTimestamp)
            .ToListAsync(cancellationToken);
        return [.. entities.Select(s => Served(db, s))];
    }

    /// <summary>
    /// Get state spans for multiple categories. With <paramref name="from"/> set, runs one query
    /// for the window and one per category for spans that started before it.
    /// </summary>
    /// <param name="categories">The collection of categories to filter by.</param>
    /// <param name="from">Optional start date filter.</param>
    /// <param name="to">Optional end date filter.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A dictionary of results grouped by category.</returns>
    public virtual async Task<Dictionary<StateSpanCategory, List<StateSpan>>> GetByCategories(
        IEnumerable<StateSpanCategory> categories,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var categoryStrings = categories.Select(c => c.ToString()).ToList();

        var query = Readable(db)
            .Where(s => categoryStrings.Contains(s.Category))
            .ExcludeDuplicates();

        query = query.InWindow(s => s.StartTimestamp, null, to);

        List<StateSpanEntity> entities;
        if (from.HasValue)
        {
            entities = await query
                .OverlapsWindow(
                    s => s.StartTimestamp, s => s.EndTimestamp, from, null, open: OpenSpanRule.OnlyWhenStartedInWindow)
                .ToListAsync(cancellationToken);

            // A store with never-closed spans can hold any number of open spans from before
            // the window.
            foreach (var category in categoryStrings)
            {
                var before = query.Where(s => s.Category == category && s.StartTimestamp < from.Value);

                // An exclusive span older than a newer closed one is not in effect, even if open.
                if (CarryInPartitions.TryGetValue(category, out var partition))
                {
                    // A span that ends at its own start ends nothing (StateSpanSuccession.EndsNothing), so it
                    // leaves the span before it in effect.
                    var newest = await before
                        .Where(s => s.EndTimestamp != s.StartTimestamp)
                        .GroupBy(partition)
                        .Select(g => g
                            .OrderByDescending(s => s.StartTimestamp)
                            .ThenByDescending(s => s.Id)
                            .First())
                        .ToListAsync(cancellationToken);
                    entities.AddRange(newest.Where(s => s.EndTimestamp == null));
                }
                else if (StateSpanSuccession.ExclusiveCategories.Contains(category))
                {
                    var newest = await NewestFirst(before).FirstOrDefaultAsync(cancellationToken);
                    if (newest is { EndTimestamp: null })
                        entities.Add(newest);
                }
                else
                {
                    var open = await NewestFirst(before.Where(s => s.EndTimestamp == null))
                        .Take(OpenCarryInLimit + 1)
                        .ToListAsync(cancellationToken);

                    if (open.Count > OpenCarryInLimit)
                    {
                        open.RemoveAt(OpenCarryInLimit);
                        _logger.LogDebug(
                            "More than {Limit} open {Category} spans started before {From}; returning only the newest",
                            OpenCarryInLimit, category, from.Value);
                    }

                    entities.AddRange(open);
                }
            }

            entities = entities.OrderByDescending(s => s.StartTimestamp).ToList();
        }
        else
        {
            entities = await query
                .OrderByDescending(s => s.StartTimestamp)
                .ToListAsync(cancellationToken);
        }

        // Group results by category
        var result = categories.ToDictionary(c => c, c => new List<StateSpan>());

        foreach (var span in entities.Select(s => Served(db, s)))
            result[span.Category].Add(span);

        return result;
    }

    private static IQueryable<StateSpanEntity> NewestFirst(IQueryable<StateSpanEntity> spans) =>
        spans.OrderByDescending(s => s.StartTimestamp).ThenByDescending(s => s.Id);

    #region Activity Compatibility Methods

    /// <summary>The spans of an activity category that are activities, not an exercise written from a treatment.</summary>
    internal static IQueryable<StateSpanEntity> Activities(IQueryable<StateSpanEntity> spans) =>
        spans.Where(StateSpanOrigin.WrittenFromActivity);

    /// <summary>
    /// Get state spans that represent Activity records (Exercise, Sleep, Illness, Travel categories)
    /// </summary>
    /// <param name="count">The maximum number of spans to return.</param>
    /// <param name="skip">The number of spans to skip.</param>
    /// <param name="from">The earliest start time to include, inclusive.</param>
    /// <param name="to">The latest start time to include, inclusive.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A collection of state spans representing activities, none for a share, which reads no activity.</returns>
    public async Task<IEnumerable<StateSpan>> GetActivityStateSpansAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if (db.IsShareContext)
            return [];

        var query = Activities(db.StateSpans.AsNoTracking())
            .InWindow(s => s.StartTimestamp, from, to)
            .ExcludeDuplicates();

        var entities = await query
            .OrderByDescending(s => s.StartTimestamp)
            .Skip(skip)
            .Take(count)
            .ToListAsync(cancellationToken);

        return entities.Select(StateSpanMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public Task<DateTime?> GetLatestActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default
    ) => GetLatestStartAsync(source, StateSpanOrigin.ActivityCategories, activities: true, notAfter, cancellationToken);

    /// <inheritdoc />
    public Task<DateTime?> GetLatestNonActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default
    ) => GetLatestStartAsync(source, NonActivityCategories, activities: false, notAfter, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, DateTime>> GetOpenFromSourceAsync(
        string source, StateSpanCategory category, CancellationToken cancellationToken = default)
    {
        var name = category.ToString();
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.StateSpans.AsNoTracking()
            .Where(s => s.Source == source && s.Category == name && s.EndTimestamp == null && s.LegacyId != null)
            .ToDictionaryAsync(s => s.LegacyId!, s => s.StartTimestamp, StringComparer.Ordinal, cancellationToken);
    }

    /// <summary>
    /// One <c>max</c> probe per category, because an <c>IN</c> list cannot use the min/max index
    /// transform on <c>(tenant_id, source, category, start_timestamp DESC)</c> and would walk every
    /// span of the source. The categories are a closed set, so the greatest probe is the answer.
    /// </summary>
    private async Task<DateTime?> GetLatestStartAsync(
        string source,
        IReadOnlyList<string> categories,
        bool activities,
        DateTime notAfter,
        CancellationToken cancellationToken
    )
    {
        await using var ctx = await _contexts.CreateAsync(cancellationToken);
        var firstCategory = activities ? 4 : 3;
        var origin = activities ? $"AND {StateSpanOrigin.NotWrittenFromTreatmentSql(3)}" : "";
        var arms = categories.Select((_, i) => $$"""
            SELECT max(s.start_timestamp) AS v FROM state_spans s
            WHERE LIVE_ROWS(s)
              AND s.source = {1} AND s.start_timestamp <= {2} AND s.category = {{{i + firstCategory}}}
              {{origin}}
            """);
        // Stryker disable once String : the join text is exercised only by the Postgres integration tests, which Stryker.NET does not run
        var union = string.Join(" UNION ALL ", arms);
        var sql = LiveRows.Expand(
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            $"SELECT max(p.v) AS \"Value\" FROM ({union}) p",
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            "{0}",
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            "s");
        object[] parameters = activities
            ? [ctx.TenantId, source, notAfter, StateSpanMetadataExtensions.TreatmentsCollectionJson, .. categories]
            : [ctx.TenantId, source, notAfter, .. categories];
        return await ctx.Database
            .SqlQueryRaw<DateTime?>(sql, parameters)
            .SingleAsync(cancellationToken);
    }

    /// <summary>
    /// Get a state span by ID that represents an Activity record
    /// </summary>
    /// <param name="id">The unique identifier (GUID or legacy string ID).</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The activity state span, or null if not found.</returns>
    public async Task<StateSpan?> GetActivityStateSpanByIdAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if (db.IsShareContext)
            return null;

        var entity = await FindByIdAsync(Activities(db.StateSpans.AsNoTracking()), id, cancellationToken);

        return entity != null ? StateSpanMapper.ToDomainModel(entity) : null;
    }

    /// <summary>
    /// Create multiple state spans from Activities
    /// </summary>
    /// <param name="stateSpans">The collection of activity state spans to create.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The activity state spans created or updated.</returns>
    public async Task<BulkWrite<StateSpan>> CreateActivitiesAsStateSpansAsync(
        IEnumerable<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        var upserted = await UpsertBatchAsync(stateSpans.ToList(), origin, keyed: false, cancellationToken);
        List<StateSpan> Of(Func<UpsertOutcome, bool> outcome) =>
            [.. upserted.Where(w => w.Outcome is { } o && outcome(o)).Select(w => w.Span)];
        return new BulkWrite<StateSpan>(Of(_ => true), upserted.Count(w => w.Outcome is null && !w.HeldByAnotherSource))
        {
            Updated = Of(o => o == UpsertOutcome.Updated),
            Unchanged = Of(o => o == UpsertOutcome.Unchanged),
        };
    }

    /// <summary>
    /// Update an existing Activity state span
    /// </summary>
    /// <param name="id">The unique identifier of the activity to update.</param>
    /// <param name="stateSpan">The updated activity state span data.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated activity state span, or null if not found.</returns>
    public Task<StateSpan?> UpdateActivityStateSpanAsync(
        string id,
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => EditByIdAsync(
        id, stateSpan, Activities, keepRecordId: true, origin, cancellationToken);

    /// <summary>
    /// Delete an Activity state span by ID
    /// </summary>
    /// <param name="id">The unique identifier of the activity to delete.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The spans deleted, the requested one first, with the other copies in its duplicate group.</returns>
    public async Task<IReadOnlyList<StateSpan>> DeleteActivityStateSpanAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(
            Activities(db.StateSpans), id, cancellationToken);

        return entity == null ? [] : await SoftDeleteWithCopiesAsync(db, entity, origin, cancellationToken);
    }

    #endregion
}
