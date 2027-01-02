using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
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
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Logging;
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

    /// <summary>Publishes a committed write. Uncancellable, as <see cref="RecordChangePublisherExtensions.PublishWrittenAsync"/>.</summary>
    private Task PublishAsync(RecordsChanged change) =>
        _changes?.PublishAsync(change, CancellationToken.None) ?? Task.CompletedTask;

    /// <summary>A row a write created or updated, and the span announced for it.</summary>
    private readonly record struct WrittenSpan(StateSpanEntity Row, StateSpan Span);

    private static IReadOnlyList<WrittenSpan> AsStored(IEnumerable<StateSpanEntity> rows) =>
        [.. rows.Select(row => new WrittenSpan(row, StateSpanMapper.ToDomainModel(row)))];

    /// <summary>
    /// The change every write of spans announces. It takes the rows, so that <see cref="RecordTypeChange.Hidden"/>
    /// is read from them and no write has to say it.
    /// </summary>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="created">The spans created.</param>
    /// <param name="updated">The spans updated.</param>
    /// <param name="deleted">
    /// The spans deleted, and the old form of each span an update moved to another category, under the id it keeps.
    /// </param>
    /// <param name="moves">The spans whose duplicate flag the write changed after their rows were read.</param>
    /// <param name="beside">
    /// The rows of <paramref name="moves"/> the write did not itself write: one reads now show is announced as
    /// updated, and one they now hide is <see cref="RecordTypeChange.Replaced"/>.
    /// </param>
    /// <param name="neighbours">
    /// The other spans the write ended, released or sent again, as stored. Those not named above are announced as
    /// updated, and as <see cref="RecordTypeChange.Settled"/>.
    /// </param>
    private static RecordsChanged ChangeOf(
        WriteOrigin origin,
        IReadOnlyList<WrittenSpan>? created = null,
        IReadOnlyList<WrittenSpan>? updated = null,
        IReadOnlyList<StateSpan>? deleted = null,
        CopyMoves? moves = null,
        IReadOnlyList<StateSpanEntity>? beside = null,
        IReadOnlyList<StateSpanEntity>? neighbours = null)
    {
        created ??= [];
        updated ??= [];
        beside ??= [];
        IReadOnlyCollection<Guid> settled = [];
        if (neighbours is not null)
        {
            var named = created.Concat(updated).Select(written => written.Row).Concat(beside).Select(row => row.Id).ToHashSet();
            List<StateSpanEntity> unnamed = [.. neighbours.Where(row => !named.Contains(row.Id))];
            updated = [.. updated, .. AsStored(unnamed)];
            settled = [.. unnamed.Select(row => row.Id)];
        }

        var copies = created.Concat(updated).Select(written => written.Row).Concat(beside)
            .Where(row => row.IsDuplicate)
            .Select(row => row.Id);
        var hidden = (moves ?? CopyMoves.None).HiddenWith(copies).ToHashSet();
        return new RecordsChanged(
        [
            new RecordTypeChange(
                typeof(StateSpan),
                origin,
                [.. created.Select(written => written.Span)],
                [
                    .. updated.Select(written => written.Span),
                    .. beside.Where(row => !hidden.Contains(row.Id)).Select(StateSpanMapper.ToDomainModel),
                ],
                deleted ?? [])
            {
                Hidden = hidden,
                Outranked = (moves ?? CopyMoves.None).Hidden,
                Joined = (moves ?? CopyMoves.None).Joined,
                Settled = settled,
                Replaced = [.. beside.Where(row => hidden.Contains(row.Id)).Select(StateSpanMapper.ToDomainModel)],
            },
        ]);
    }

    /// <summary>The spans a delete of one source's took, with the copies shown in their place as updated.</summary>
    internal static async Task<RecordsChanged> ChangeOfDeletedAsync(
        NocturneDbContext db, AuditedSoftDeleteResult<StateSpanEntity> deleted, CancellationToken ct) =>
        ChangeOf(
            WriteOrigin.Live,
            updated: AsStored(await StoredAsync(db, deleted.Promoted, ct)),
            deleted: [.. deleted.Entities.Select(StateSpanMapper.ToDomainModel)]);

    /// <summary>The change that announces <paramref name="reopened"/>, live spans as stored, for a delete that names no record.</summary>
    internal static RecordsChanged ChangeOfReopened(IReadOnlyList<StateSpanEntity> reopened) =>
        ChangeOf(WriteOrigin.Live, neighbours: reopened);

    /// <summary>
    /// The change that tells clients of the stored spans a link pass outside a write moved: those of
    /// <paramref name="moves"/> reads now hide, and the ones they show in their place.
    /// </summary>
    internal static async Task<RecordsChanged> ChangeOfLinkedAsync(NocturneDbContext db, CopyMoves moves, CancellationToken ct) =>
        new(
        [
            .. ChangeOf(
                WriteOrigin.Live, moves: moves with { Joined = [] },
                beside: await StoredAsync(db, moves.Hidden.Union(moves.Promoted).Union(moves.Joined), ct))
                .Changes.Select(change => change with { Reannounced = true }),
        ]);

    /// <summary>The span <paramref name="row"/> is before an edit moves it to <paramref name="category"/>, or none when it stays.</summary>
    private static IReadOnlyList<StateSpan> VacatedBy(StateSpanEntity row, StateSpanCategory category) =>
        row.Category == category.ToString() ? [] : [StateSpanMapper.ToDomainModel(row)];

    /// <summary>
    /// Get state spans with optional filtering
    /// </summary>
    /// <param name="category">Optional category filter.</param>
    /// <param name="state">Optional state name filter.</param>
    /// <param name="from">Optional start date filter (includes spans ending after this date).</param>
    /// <param name="to">Optional end date filter (includes spans starting before this date).</param>
    /// <param name="source">Optional source filter.</param>
    /// <param name="active">Optional filter, as <see cref="IStateSpanRepository.GetStateSpansAsync"/> reads it.</param>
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
        return category is { } held && from is { } start && to is { } end
            ? await HistoryReadWindow.BetweenChangesAsync(
                this, (held, "page", state, source, active, count, skip, descending), [start, end],
                ChangesOf(held, cancellationToken), ReadAsync)
            : await ReadAsync();

        async Task<IEnumerable<StateSpan>> ReadAsync()
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            return await PageAsync(
                db, BuildFilteredQuery(db, category, state, from, to, source, active),
                count, skip, descending, cancellationToken);
        }
    }

    /// <summary>Every instant at which a span of <paramref name="category"/> starts, ends or passes its longest run.</summary>
    private Func<DateTime, DateTime, Task<List<DateTime>>> ChangesOf(
        StateSpanCategory category, CancellationToken cancellationToken) => async (from, to) =>
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var spans = await BuildFilteredQuery(db, category, null, from, to, null, null)
            .Select(s => new { s.StartTimestamp, s.EndTimestamp })
            .ToListAsync(cancellationToken);
        var ends = spans.Select(s => s.EndTimestamp).OfType<DateTime>().ToList();
        return
        [
            .. spans.Select(s => s.StartTimestamp),
            .. ends,
            // TemporaryTargetRuns reads an end at its millisecond.
            .. ends.Select(end => end.ToMills().ToUtcDateTime()),
            .. StateSpanLongestRun.Of(category) is { } longest ? spans.Select(s => s.StartTimestamp + longest) : [],
        ];
    };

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
    /// The live spans the reader of <paramref name="db"/> may read, as it may know them. A clamped member knows no source
    /// that <see cref="WithheldSpanSources"/> withholds. A share knows a span's bounds
    /// and kind, and a clamped one no start before its window. The rest is left out before a query filters or orders by
    /// it, so a share cannot learn it by asking for a source, or for the spans that began by a time.
    /// </summary>
    private static IQueryable<StateSpanEntity> Readable(NocturneDbContext db)
    {
        var spans = db.StateSpans.AsNoTracking();
        if (!db.IsShareContext)
            return spans.WithSourcesShownTo(db);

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
            : db.AsAnswered(row, span);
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
        {
            var stored = StateSpan.StoredSource(source);
            query = query.Where(s => s.Source == stored);
        }

        query = query.OverlapsWindow(s => s.StartTimestamp, s => s.EndTimestamp, from, to);
        if (from is { } windowStart)
            query = query.WhereCanRunAt(windowStart);

        if (active.HasValue)
        {
            var running = query.Where(s => s.EndTimestamp == null).WhereCanRunAt(db.Clock.GetUtcNow().UtcDateTime);
            query = active.Value ? running : query.Where(s => !running.Any(r => r.Id == s.Id));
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

        var entity = await Readable(db).FirstOrDefaultAsync(
            s => s.LegacyId != null && forms.Contains(s.LegacyId),
            cancellationToken
        );

        if (entity == null && Guid.TryParse(id, out var guidId))
        {
            entity = await Readable(db).FirstOrDefaultAsync(
                s => s.Id == guidId,
                cancellationToken
            );
        }

        return entity != null ? Served(db, entity) : null;
    }

    /// <inheritdoc />
    public Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => UpsertKeyedAsync(stateSpan, writable: null, origin, cancellationToken);

    /// <inheritdoc />
    public Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => UpsertKeyedAsync(stateSpan, writable, origin, cancellationToken);

    private async Task<StateSpan> UpsertKeyedAsync(
        StateSpan stateSpan, IReadOnlySet<StateSpanCategory>? writable, WriteOrigin origin, CancellationToken cancellationToken)
    {
        var upsert = (await UpsertAsync(
            [stateSpan], origin, keyed: true, activities: false, cancellationToken, writable))[0];
        return upsert.HeldByAnotherSource
            ? throw new RecreationBlockedException(
                nameof(StateSpan), RecreationBlockedException.LegacyIdIdentity(stateSpan.OriginalId!))
            : upsert.Span;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpanUpsert>> BulkUpsertAsync(
        IEnumerable<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => await UpsertAsync(stateSpans.ToList(), origin, keyed: false, activities: false, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// A fold hands back spans it read past the writer's history clamp, so they are found past it too. One the clamp
    /// hides is not answered, and is updated only while it stays out of the window
    /// (<see cref="HistoryClampRefusalException"/>) or when the same write takes away the span that ended it, which
    /// would reopen it anyway (<see cref="WithheldSpanSources"/>).
    /// </remarks>
    public async Task<IReadOnlyList<StateSpan?>> UpdateStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        var update = await AgainAfterAnEditAsync(async () =>
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            return await UpdateBatchAsync(db, stateSpans, cancellationToken);
        });
        if (update.Read)
            await PublishCommittedAsync(update.Change(origin), update.Committed);
        return update.Committed;
    }

    private static async Task<T> AgainAfterAnEditAsync<T>(Func<Task<T>> write)
    {
        try
        {
            return await PersonEdits.AgainAsync<StateSpanEntity, T>(write);
        }
        catch (BecameAnotherRecordException)
        {
            return await PersonEdits.AgainAsync<StateSpanEntity, T>(write);
        }
    }

    /// <summary>A stored span an upload writes over became another kind of record since it was read.</summary>
    private sealed class BecameAnotherRecordException : Exception;

    /// <summary>What <see cref="UpdateBatchAsync"/> wrote, to announce once it is committed.</summary>
    /// <param name="Read">Whether any span named a row to read.</param>
    /// <param name="Committed">Per input span, the row it updated, if any.</param>
    /// <param name="Updated">The rows changed.</param>
    /// <param name="Neighbours">The other spans the settle changed.</param>
    private sealed record SpanUpdate(
        bool Read, IReadOnlyList<StateSpan?> Committed, IReadOnlyList<WrittenSpan> Updated,
        IReadOnlyList<StateSpanEntity> Neighbours)
    {
        public RecordsChanged Change(WriteOrigin origin) =>
            ChangeOf(origin, updated: Updated, neighbours: Neighbours);
    }

    /// <summary>The write of <see cref="UpdateStateSpansAsync"/> through <paramref name="db"/>, not announced.</summary>
    private static async Task<SpanUpdate> UpdateBatchAsync(
        NocturneDbContext db, IReadOnlyList<StateSpan> stateSpans, CancellationToken cancellationToken)
    {
        AtRecordTime(stateSpans);
        var ids = stateSpans.Select(s => s.Id).OfType<string>().Distinct().ToList();
        if (ids.Count == 0)
            return new SpanUpdate(false, [.. stateSpans.Select(_ => (StateSpan?)null)], [], []);

        var guids = ids.Select(id => Guid.TryParse(id, out var guid) ? guid : (Guid?)null).OfType<Guid>().ToList();
        var forms = LegacyIdCase.LookupForms(ids);
        var named = db.StateSpans.Where(s => (s.LegacyId != null && forms.Contains(s.LegacyId)) || guids.Contains(s.Id));
        var entities = await named.ToListAsync(cancellationToken);
        HashSet<StateSpanEntity> hidden = new(ReferenceEqualityComparer.Instance);
        if (db.HistoryClamped)
        {
            var shown = entities.Select(e => e.Id).ToList();
            hidden.UnionWith(await db.WriteWithHistoryClampLiftedAsync(
                token => named.Where(s => !shown.Contains(s.Id)).ToListAsync(token), cancellationToken));
            entities.AddRange(hidden);
        }

        // A mark one kept from when the window showed it does not say that this write reopens it.
        foreach (var span in hidden)
            span.ReopenedIntoWindow = false;
        var byOriginalId = FirstArrivedByKey(entities.Where(e => e.LegacyId != null));
        var byId = entities.ToDictionary(e => e.Id.ToString(), StringComparer.OrdinalIgnoreCase);
        var superseders = await SupersedersOfAsync(db, entities, hidden, cancellationToken);
        var settlement = new StateSpanSettlement(db, entities, superseders);

        var updated = new List<StateSpanEntity?>(stateSpans.Count);
        var mapped = new List<(StateSpanEntity Entity, StateSpan Sent, SpanEndBy EndBy)>();
        foreach (var stateSpan in stateSpans)
        {
            var entity = stateSpan.Id is { } id ? byOriginalId.GetValueOrDefault(LegacyIdCase.Stored(id)!) ?? byId.GetValueOrDefault(id) : null;
            if (entity is not null && !IsStillAsRead(entity, stateSpan))
                entity = null;
            updated.Add(entity);
            if (entity is null)
                continue;

            // A fold works for Nocturne, not for the person whose request it can run in.
            var (sent, endBy) = PersonEdits.Onto(entity, stateSpan, writer: null, SpanEndBy.Fold);
            mapped.Add((entity, sent, endBy));
            entity.EditKeepingSyncKey(() => StateSpanMapper.UpdateEntity(entity, sent));
        }

        // Ends are decided once every span is mapped, so a superseder the fold moves is judged where it now starts, and
        // the latest first, so one the fold ends at its own start no longer ends the span before it.
        foreach (var (entity, sent, endBy) in mapped.OrderByDescending(m => m.Entity.StartTimestamp))
            settlement.Take(entity, sent, endBy);

        var neighbours = await settlement.SaveAsync(
            cancellationToken,
            () => RefuseMovedIntoWindow(db, hidden.Where(s => !s.ReopenedIntoWindow)));
        var changed = updated.OfType<StateSpanEntity>().Distinct().Where(settlement.Wrote);
        IReadOnlyList<StateSpan?> committed = [.. updated.Select(e => e is null || hidden.Contains(e) ? null : db.AsAnswered(e, settlement.Answer(e)))];
        return new SpanUpdate(
            true, committed, [.. changed.Select(row => new WrittenSpan(row, settlement.Answer(row)))], neighbours);
    }

    /// <summary>
    /// Whether <paramref name="row"/> is still the row <paramref name="span"/> was read from, under the source and category
    /// it had then. A key can pass to another row between the read and the write.
    /// </summary>
    private static bool IsStillAsRead(StateSpanEntity row, StateSpan span) =>
        (span.RecordId is not { } read || read == row.Id)
        && string.Equals(row.Source ?? "", span.Source ?? "", StringComparison.Ordinal)
        && row.Category == span.Category.ToString();

    /// <inheritdoc />
    /// <remarks>
    /// Every row is mapped before any end is decided, so a superseder the rewrite moves is judged where it
    /// now starts. A row that keeps a superseded end whose superseder moved is written open, and every row
    /// then settles with its neighbours (<see cref="StateSpanSettlement"/>).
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
        var (written, updated, vacated, neighbours) = await AgainAfterAnEditAsync(async () =>
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            return await db.ExecuteInTransactionAsync(ct => RewriteAsync(db, ct), ct: cancellationToken);
        });

        if (written.Count > 0)
            await PublishAsync(ChangeOf(origin, updated: updated, deleted: vacated, neighbours: neighbours));
        return written;

        async Task<(IReadOnlyList<string> Written, IReadOnlyList<WrittenSpan> Updated, IReadOnlyList<StateSpan> Vacated, IReadOnlyList<StateSpanEntity> Neighbours)>
            RewriteAsync(NocturneDbContext db, CancellationToken ct)
        {
            var rows = await db.StateSpans
                .Where(s => s.Source == source
                    && s.LegacyId != null && ids.Contains(s.LegacyId) && categories.Contains(s.Category))
                .ToListAsync(ct);
            var superseders = await db.SupersedersAsync(rows, ct);
            var settlement = new StateSpanSettlement(db, rows, superseders);
            var moved = await MovedByAPersonAsync(
                db, [.. rows.Where(row => row.Category != sent[row.LegacyId!].Category.ToString()).Select(row => row.Id)], ct);
            var writes = rows.ToDictionary(
                row => row.Id,
                row => PersonEdits.Onto(
                    row, moved.Contains(row.Id) ? TimesAndStateOf(row, sent[row.LegacyId!]) : sent[row.LegacyId!],
                    writer: null, SpanEndBy.Upload));
            var vacated = new List<StateSpan>();
            foreach (var row in rows)
            {
                var write = writes[row.Id].Sent;
                vacated.AddRange(VacatedBy(row, write.Category));
                if (moved.Contains(row.Id))
                    (row.State, row.StartTimestamp) = (write.State ?? string.Empty, write.StartTimestamp);
                else
                    row.UpsertKeepingSyncKey(() => StateSpanMapper.UpdateEntity(row, write));
            }

            foreach (var row in rows)
                settlement.Take(row, writes[row.Id].Sent, writes[row.Id].EndBy);

            var neighbours = await settlement.SaveAsync(ct);
            return (
                Written: rows.Select(r => r.LegacyId!).ToList(),
                Updated: [.. rows.Where(settlement.Wrote).Select(row => new WrittenSpan(row, settlement.Answer(row)))],
                Vacated: vacated,
                Neighbours: neighbours);
        }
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
        return await ReadAroundAsync(db, category, from, through, followingSources, following, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> GetStateSpansAroundPastClampAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.WriteWithHistoryClampLiftedAsync(
            token => ReadAroundAsync(db, category, from, through, followingSources, following, token), cancellationToken);
    }

    private static async Task<IReadOnlyList<StateSpan>> ReadAroundAsync(
        NocturneDbContext db,
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken)
    {
        var spans = FoldRows(db, category);
        var query = spans.OverlapsWindow(
            s => s.StartTimestamp, s => s.EndTimestamp, from, through, open: OpenSpanRule.AlwaysRead);
        foreach (var source in followingSources.Select(s => string.IsNullOrEmpty(s) ? null : StateSpan.StoredSource(s)).Distinct())
        {
            var after = spans.Where(s => s.StartTimestamp > through);
            if (source is not null)
                after = after.Where(s => s.Source == source);
            query = query.Concat(after.OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id).Take(following));
        }

        return [.. (await query.ToListAsync(cancellationToken)).DistinctBy(s => s.Id).Select(StateSpanMapper.ToDomainModel)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default)
    {
        if (originalIds.Count == 0)
            return [];

        var forms = LegacyIdCase.LookupForms(originalIds);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var rows = await db.StateSpans.AsNoTracking()
            .Where(s => s.LegacyId != null && forms.Contains(s.LegacyId))
            .ToListAsync(cancellationToken);
        return [.. rows.Select(StateSpanMapper.ToDomainModel)];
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
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await ReadKeyedOrEndingAsync(db, category, originalIds, endingAt, firstSuspensionAfter, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingPastClampAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.WriteWithHistoryClampLiftedAsync(
            token => ReadKeyedOrEndingAsync(db, category, originalIds, endingAt, firstSuspensionAfter, token), cancellationToken);
    }

    private static async Task<IReadOnlyList<StateSpan>> ReadKeyedOrEndingAsync(
        NocturneDbContext db,
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken)
    {
        if (originalIds.Count == 0 && endingAt.Count == 0 && firstSuspensionAfter.Count == 0)
            return [];

        DateTime? first = endingAt.Count == 0 ? null : endingAt.Min();
        DateTime? last = endingAt.Count == 0 ? null : endingAt.Max();
        DateTime? from = endingAt.Concat(firstSuspensionAfter).Select(t => (DateTime?)t).Min();
        var keys = LegacyIdCase.LookupForms(originalIds);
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
            SELECT * FROM state_spans WHERE id = ANY(ARRAY(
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
                SELECT id FROM chain))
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
    /// (<see cref="StateSpanSettlement.Take"/>). Every row the batch moves, inserts or changes then settles
    /// with its neighbours (<see cref="StateSpanSettlement.SaveAsync"/>), the step the republish takes. A batch
    /// that leaves a row the writer's history clamp hides inside the window writes nothing
    /// (<see cref="HistoryClampRefusalException"/>).
    /// </remarks>
    /// <param name="db">The context the spans are written through.</param>
    /// <param name="stateSpans">The spans to write.</param>
    /// <param name="keyed">
    /// Whether the spans are a v4 client's, which <see cref="KeyedWriteOver"/> weighs against the rows their
    /// original ids name, as it does a connector publish's (<see cref="UpstreamFingerprintScope.IsConnectorPublish"/>).
    /// A Nightscout pull (<see cref="NightscoutPull"/>) is written as a v1/v3 fold is: it restates a whole site, whose
    /// records name every uploader that sent them there. It keeps the category a person gave a span
    /// (<see cref="MovedByAPersonAsync"/>), and the whole span where Nocturne folded it (<see cref="IsFolded"/>). A
    /// connector that sends a span itself leaves it whole where its record <see cref="MakesOneCategory"/>.
    /// </param>
    /// <param name="activities">Whether the spans are mapped from activities (<see cref="WithKeptLength"/>).</param>
    /// <param name="keepsMetadata">
    /// Whether a stored span keeps each metadata key it holds that the span sent for it does not set.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="writable">The categories the writer may write a stored span of; null for every one.</param>
    /// <returns>What was written, which the caller links and announces once it is committed (<see cref="LinkAndPublishAsync"/>).</returns>
    private async Task<SpanUpsertBatch> UpsertBatchAsync(
        NocturneDbContext db,
        IReadOnlyList<StateSpan> stateSpans,
        bool keyed,
        bool activities,
        bool keepsMetadata,
        CancellationToken cancellationToken,
        IReadOnlySet<StateSpanCategory>? writable = null)
    {
        var guarded = (keyed || UpstreamFingerprintScope.IsConnectorPublish) && !NightscoutPull.IsUnderWay;
        AtRecordTime(stateSpans);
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
        var superseders = await SupersedersOfAsync(db, notDeleted, hidden, cancellationToken);
        var settlement = new StateSpanSettlement(db, notDeleted, superseders);
        var movedByAPerson = NightscoutPull.IsUnderWay
            ? await MovedByAPersonAsync(
                db,
                [.. stateSpans.Where(s => s.OriginalId is { Length: > 0 } id
                        && governingByOriginalId.TryGetValue(id, out var row) && row.Category != s.Category.ToString())
                    .Select(s => governingByOriginalId[s.OriginalId!].Id).Distinct()],
                cancellationToken)
            : [];
        // A connector that copies another Nocturne sends the category a person gave the span there, so here the category
        // alone does not tell who moved it. A v4 client is no sync, and still writes the times.
        var synced = keyed && _auditContext.IsSystemWriter();
        var movedFromASync = synced
            ? await InACategoryOfAPersonAsync(
                db,
                [.. stateSpans.Where(s => MakesOneCategory(s) && s.OriginalId is { Length: > 0 } id
                        && governingByOriginalId.TryGetValue(id, out var row) && row.Source == s.Source && IsAnotherKind(CategoryOf(row), s))
                    .Select(s => governingByOriginalId[s.OriginalId!].Id).Distinct()],
                cancellationToken)
            : [];

        var written = new List<(StateSpanEntity Row, StateSpan Sent, UpsertOutcome? Outcome, bool Held)>(stateSpans.Count);
        var spansKept = new Dictionary<int, StateSpanCategory>();
        var uploadedOver = new Dictionary<StateSpanEntity, StateSpan>(ReferenceEqualityComparer.Instance);
        var inserted = new List<StateSpanEntity>();
        var vacated = new List<StateSpan>();
        foreach (var stateSpan in stateSpans)
        {
            var hasOriginalId = !string.IsNullOrEmpty(stateSpan.OriginalId);
            if (hasOriginalId && governingByOriginalId.TryGetValue(stateSpan.OriginalId!, out var governing))
            {
                if (writable is not null && CategoryOf(governing) is var stored && !writable.Contains(stored))
                    throw new StateSpanCategoryRefusedException(stored);

                if (governing.DeletedAt != null)
                {
                    written.Add((governing, stateSpan, null, false));
                    continue;
                }

                var upload = !guarded && !NightscoutPull.IsUnderWay;
                var folded = !keyed && IsFolded(stateSpan);
                var judged = upload || (!NightscoutPull.IsUnderWay && hidden.Contains(governing));
                var moved = movedFromASync.Contains(governing.Id) || (folded && IsAnotherKind(CategoryOf(governing), stateSpan));
                if (moved && !upload)
                {
                    written.Add((governing, stateSpan, UpsertOutcome.Unchanged, false));
                    continue;
                }

                var write = judged && IsAnotherKindOfRecord(governing, stateSpan)
                        ? KeyedWrite.Nothing
                    : guarded ? KeyedWriteOver(governing, stateSpan)
                    : movedByAPerson.Contains(governing.Id) && governing.Category != stateSpan.Category.ToString() ? KeyedWrite.TimesAndState
                    : KeyedWrite.Whole;
                if (write == KeyedWrite.Nothing)
                {
                    _logger.LogWarning(
                        "State span {LegacyId} from {Source} was not written: row {RowId} of {StoredSource} holds its legacy id",
                        stateSpan.OriginalId, stateSpan.Source, governing.Id, governing.Source);
                    if (upload)
                        spansKept[written.Count] = CategoryOf(governing);
                    written.Add((governing, stateSpan, null, true));
                    continue;
                }

                if (upload || folded || (synced && MakesOneCategory(stateSpan) && !IsAnotherKind(CategoryOf(governing), stateSpan)))
                    uploadedOver[governing] = stateSpan;

                // A fold opens the pump modes, for Nocturne and not for the person in whose request it can run.
                var writer = !keyed && stateSpan.Category == StateSpanCategory.PumpMode ? null : _auditContext;
                var kept = activities
                    ? WithKeptLength(governing, stateSpan, endsRunning: IsWritersOwn(governing, stateSpan), writer) : stateSpan;
                var (sent, endBy) = PersonEdits.Onto(
                    governing, write == KeyedWrite.TimesAndState ? TimesAndStateOf(governing, kept) : kept,
                    writer, SpanEndBy.Upload);
                if (sent.LeavesOutEveryLaterReading())
                {
                    if (keyed)
                        throw new DataExclusionWithoutEndException();
                    written.Add((governing, stateSpan, UpsertOutcome.Unchanged, false));
                    continue;
                }

                vacated.AddRange(VacatedBy(governing, sent.Category));
                AsWrittenBy(writer, governing, sent, () =>
                {
                    var held = governing.MetadataJson;
                    if (write == KeyedWrite.TimesAndState)
                    {
                        (governing.State, governing.StartTimestamp) = (sent.State ?? string.Empty, sent.StartTimestamp);
                        if (!EditedUpstream(governing))
                            governing.UpsertKeepingSyncKey(() => governing.Source = stateSpan.Source);
                    }
                    else if (EditedUpstream(governing))
                        governing.EditKeepingSyncKey(() => StateSpanMapper.UpdateEntity(governing, sent));
                    else
                        governing.UpsertKeepingSyncKey(() => StateSpanMapper.UpdateEntity(governing, sent));
                    if (keepsMetadata)
                        governing.MetadataJson = WithMetadataOf(governing.MetadataJson, held);

                    settlement.Take(governing, sent, endBy);
                });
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

            if (stateSpan.LeavesOutEveryLaterReading())
                throw new DataExclusionWithoutEndException();

            entity.ReopenedIntoWindow = WithheldSpanSources.OpenedFromHidden(db, stateSpan);
            db.StateSpans.Add(entity);
            inserted.Add(entity);
            settlement.Take(entity, stateSpan, SpanEndBy.Upload);
            written.Add((entity, stateSpan, UpsertOutcome.Created, false));
            if (hasOriginalId)
                governingByOriginalId[stateSpan.OriginalId!] = entity;
        }

        var neighbours = await settlement.SaveAsync(
            cancellationToken,
            () => RefuseMovedIntoWindow(db, hidden),
            writable is not null ? token => LockWritableAsync(db, notDeleted, writable, token)
                : uploadedOver.Count > 0 ? token => LockUploadedOverAsync(db, uploadedOver, token)
                : null);

        IReadOnlyList<StateSpanUpsert> committed =
        [
            .. written.Zip(stateSpans, (w, input) => (Write: w, Input: input)).Select((w, index) => spansKept.TryGetValue(index, out var stored)
                ? new StateSpanUpsert(w.Input, null, w.Write.Held) { Kept = stored }
                : new StateSpanUpsert(
                    hidden.Contains(w.Write.Row) ? AsSent(w.Write.Row, w.Input) : db.AsAnswered(w.Write.Row, settlement.Answer(w.Write.Row)),
                    w.Write.Outcome, w.Write.Held)),
        ];
        return new SpanUpsertBatch(committed, inserted, Of(UpsertOutcome.Created), Of(UpsertOutcome.Updated), vacated, neighbours);

        // A span sent as stored is announced as updated when the settle changed it.
        IReadOnlyList<WrittenSpan> Of(UpsertOutcome outcome) =>
        [
            .. written
                .Where(w => outcome == (w.Outcome == UpsertOutcome.Unchanged && settlement.Wrote(w.Row) ? UpsertOutcome.Updated : w.Outcome))
                .DistinctBy(w => w.Row)
                .Select(w => new WrittenSpan(w.Row, hidden.Contains(w.Row) ? AsSent(w.Row, w.Sent) : settlement.Answer(w.Row))),
        ];
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which maps and settles <paramref name="row"/>, and marks what
    /// <paramref name="writer"/> changes on it when that is a person. What anyone else may write was settled before
    /// (<see cref="PersonEdits.Onto(StateSpanEntity, StateSpan, IAuditContext, SpanEndBy)"/>).
    /// </summary>
    private static void AsWrittenBy(IAuditContext? writer, StateSpanEntity row, StateSpan sent, Action write)
    {
        if (writer.IsPerson())
            PersonEdits.Write(row, sent, writer, write);
        else
            write();
    }

    /// <summary>What <see cref="UpsertBatchAsync"/> wrote.</summary>
    /// <param name="Committed">Per input span, what the upsert did with it.</param>
    /// <param name="Inserted">The rows added.</param>
    /// <param name="Created">The spans to announce as created.</param>
    /// <param name="Updated">The spans to announce as updated.</param>
    /// <param name="Vacated">The old form of each span moved to another category.</param>
    /// <param name="Neighbours">The other spans the settle changed.</param>
    private sealed record SpanUpsertBatch(
        IReadOnlyList<StateSpanUpsert> Committed, IReadOnlyList<StateSpanEntity> Inserted,
        IReadOnlyList<WrittenSpan> Created, IReadOnlyList<WrittenSpan> Updated,
        IReadOnlyList<StateSpan> Vacated, IReadOnlyList<StateSpanEntity> Neighbours);

    /// <summary>Upserts <paramref name="stateSpans"/> (<see cref="UpsertBatchAsync"/>), links the spans it added and announces it.</summary>
    /// <returns>Per input span, what the upsert did with it.</returns>
    private async Task<IReadOnlyList<StateSpanUpsert>> UpsertAsync(
        IReadOnlyList<StateSpan> stateSpans, WriteOrigin origin, bool keyed, bool activities,
        CancellationToken cancellationToken, IReadOnlySet<StateSpanCategory>? writable = null)
    {
        if (stateSpans.Count == 0)
            return [];

        return await OverlappingInsert.AgainAsync(() => AgainAfterAnEditAsync(async () =>
        {
            using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
            using var untold = UntoldGroups.Watch(origin);
            await using var db = await _contexts.CreateAsync(cancellationToken);
            var upsert = await UpsertBatchAsync(db, stateSpans, keyed, activities, keepsMetadata: false, cancellationToken, writable);
            // A span that a person moved is of no other source.
            if (upsert.Committed.Zip(stateSpans).Count(w => w.First.HeldByAnotherSource
                    && !(MakesOneCategory(w.Second) && w.First.Span.Category != w.Second.Category)) is > 0 and var held)
                _held?.AddHeldByAnotherSource(held);
            await LinkAndPublishAsync(db, upsert, origin, cancellationToken);
            return upsert.Committed;
        }));
    }

    /// <summary>
    /// Links the spans a committed <paramref name="upsert"/> added into their duplicate groups, and announces it.
    /// </summary>
    private async Task LinkAndPublishAsync(
        NocturneDbContext db, SpanUpsertBatch upsert, WriteOrigin origin, CancellationToken cancellationToken)
    {
        var (committed, inserted, created, updated, vacated, neighbours) = upsert;
        var writtenRows = created.Concat(updated).Select(w => w.Row).ToList();
        var moves = CopyMoves.None;
        IReadOnlyList<StateSpanEntity> beside = [];
        if (inserted.Count > 0)
        {
            try
            {
                var linked = await _linker.DeduplicateBatchAsync(
                    RecordType.StateSpan, LinkedRecordTypes.InputsOf(RecordType.StateSpan, inserted), cancellationToken);
                if (linked is not null)
                {
                    moves = new CopyMoves(linked.Hidden, linked.Promoted, linked.Joined);
                    if (origin == WriteOrigin.Live)
                        beside = await MovedBesideAsync(db, moves, writtenRows, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to deduplicate {Type} batch of {Count}", "StateSpan", inserted.Count);
            }
            catch (OperationCanceledException ex)
            {
                await PublishCommittedAsync(Written(), committed);
                CommittedWrite.Attach(ex, committed);
                throw;
            }
        }

        await PublishCommittedAsync(Written(), committed);

        RecordsChanged Written() => ChangeOf(origin, created, updated, vacated, moves, beside, neighbours);
    }

    /// <summary>The stored spans outside <paramref name="written"/> that <paramref name="moves"/> hid or made reads show.</summary>
    private static async Task<IReadOnlyList<StateSpanEntity>> MovedBesideAsync(
        NocturneDbContext db, CopyMoves moves, IEnumerable<StateSpanEntity> written, CancellationToken ct)
    {
        return await StoredAsync(db, moves.Hidden.Union(moves.Promoted).Except(written.Select(row => row.Id)), ct);
    }

    /// <summary>The live spans of <paramref name="ids"/> the caller can read, as stored, by start.</summary>
    private static async Task<IReadOnlyList<StateSpanEntity>> StoredAsync(
        NocturneDbContext db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        Guid[] wanted = [.. ids];
        return wanted.Length == 0
            ? []
            : await db.StateSpans.AsNoTracking()
                .Where(s => wanted.Contains(s.Id))
                .OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id)
                .ToListAsync(ct);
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

    /// <summary>
    /// Locks <paramref name="rows"/> to the commit, as the save is about to, and refuses when one is stored by now in a
    /// category outside <paramref name="writable"/>. Read before the save, since the save may write the category too, and
    /// past the writer's history clamp, which can hide a row another writer moved meanwhile.
    /// </summary>
    private static async Task LockWritableAsync(
        NocturneDbContext db, IReadOnlyCollection<StateSpanEntity> rows, IReadOnlySet<StateSpanCategory> writable,
        CancellationToken ct)
    {
        if (rows.Count == 0)
            return;

        Guid[] ids = [.. rows.Select(r => r.Id)];
        await LockRowsAsync(db, ids, ct);
        RefuseUnwritable(await db.StateSpans.IncludingDeleted().AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(ct), writable);
    }

    /// <summary>
    /// Locks the stored spans an upload writes over to the commit, and has the batch written again
    /// (<see cref="AgainAfterAnEditAsync{T}"/>) when one became another kind of record since it was read
    /// (<see cref="IsAnotherKindOfRecord"/>).
    /// </summary>
    private static Task LockUploadedOverAsync(
        NocturneDbContext db, IReadOnlyDictionary<StateSpanEntity, StateSpan> uploadedOver, CancellationToken ct) =>
        db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                Guid[] ids = [.. uploadedOver.Keys.Select(row => row.Id)];
                await LockRowsAsync(db, ids, token);
                var now = (await db.StateSpans.IncludingDeleted().AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(token))
                    .ToDictionary(row => row.Id, CategoryOf);
                foreach (var (row, sent) in uploadedOver)
                {
                    if (now.TryGetValue(row.Id, out var stored) && IsAnotherKind(stored, sent))
                        throw new BecameAnotherRecordException();
                }

                return now.Count;
            }, ct);

    /// <summary>Locks the spans <paramref name="ids"/> the context can read to the commit, in the order every writer of several takes them in.</summary>
    internal static async Task LockRowsAsync(NocturneDbContext db, Guid[] ids, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM state_spans WHERE id = ANY({ids}) ORDER BY id FOR NO KEY UPDATE", ct);
    }

    private static void RefuseUnwritable(IEnumerable<StateSpanEntity> rows, IReadOnlySet<StateSpanCategory> writable)
    {
        foreach (var row in rows)
        {
            if (CategoryOf(row) is var stored && !writable.Contains(stored))
                throw new StateSpanCategoryRefusedException(stored);
        }
    }

    /// <summary>
    /// Locks the rows <paramref name="ids"/>, the first of which an edit or a delete by id found, to the commit, and
    /// judges the first as it is stored by now, past the writer's history clamp.
    /// </summary>
    /// <exception cref="LeftScopeException">The first is no longer a live span of <paramref name="scope"/>.</exception>
    /// <exception cref="StateSpanCategoryRefusedException">It is in a category outside <paramref name="writable"/>.</exception>
    private static async Task LockToWriteAsync(
        NocturneDbContext db, Guid[] ids, Func<IQueryable<StateSpanEntity>, IQueryable<StateSpanEntity>> scope,
        IReadOnlySet<StateSpanCategory>? writable, CancellationToken ct)
    {
        var (first, inScope) = await db.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                await LockRowsAsync(db, ids, token);
                return (
                    await db.StateSpans.AsNoTracking().Where(s => s.Id == ids[0]).ToListAsync(token),
                    await scope(db.StateSpans).AnyAsync(s => s.Id == ids[0], token));
            }, ct);
        if (writable is not null)
            RefuseUnwritable(first, writable);
        if (!inScope)
            throw new LeftScopeException();
    }

    /// <summary>The span an edit or a delete by id found is no longer one it may address.</summary>
    private sealed class LeftScopeException : Exception;

    /// <summary>
    /// The category of <paramref name="row"/>, or <see cref="StateSpanCategory.Profile"/>, which no writer is granted
    /// by a scope, for one this build does not define.
    /// </summary>
    private static StateSpanCategory CategoryOf(StateSpanEntity row) =>
        EnumNames.TryParseDefined<StateSpanCategory>(row.Category, out var category) ? category : StateSpanCategory.Profile;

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

    /// <summary>
    /// Whether <paramref name="span"/> was uploaded as a record that is written with another scope than
    /// <paramref name="row"/>, the live row that holds its original id: one of a category another scope writes
    /// (<see cref="StateSpanCategoryScopes"/>), an override of a device status over one of any other origin, or one that
    /// <see cref="IsAnotherKind"/> names. The upload was authorized for its own kind, and the id is all it says about the
    /// row. A pull and a connector's sync are held to <see cref="IsAnotherKind"/> alone, as <see cref="UpsertBatchAsync"/>
    /// says for which spans; a v4 create names the categories its caller writes instead.
    /// </summary>
    private static bool IsAnotherKindOfRecord(StateSpanEntity row, StateSpan span)
    {
        if (!Enum.TryParse<StateSpanCategory>(row.Category, out var category) || IsAnotherKind(category, span))
            return true;

        var stored = StateSpanMapper.ToDomainModel(row).Metadata;
        return category == StateSpanCategory.Override
            && span.Metadata.IsFromDeviceStatus()
            && !stored.IsFromDeviceStatus()
            // A span a device status wrote before spans named their collection.
            && (stored?.ContainsKey(StateSpanMetadataExtensions.CollectionKey) == true || row.Source != span.Source);
    }

    /// <summary>
    /// Whether <paramref name="span"/> may not write over one in <paramref name="stored"/>, nor take it back.
    /// </summary>
    private static bool IsAnotherKind(StateSpanCategory stored, StateSpan span) =>
        !StateSpanCategoryScopes.ShareAWriteScope(stored, span.Category)
        || (stored != span.Category && MakesOneCategory(span));

    /// <summary>
    /// Whether the record of <paramref name="span"/> makes spans of its category alone under an id, so that any other
    /// category there is one a person gave: an override of a device status, a pump mode, and every other span of a fold.
    /// </summary>
    private static bool MakesOneCategory(StateSpan span) =>
        span.Category == StateSpanCategory.PumpMode || IsFolded(span);

    /// <summary>
    /// Whether Nocturne made <paramref name="span"/> of a device status or of pump records, so that the category alone
    /// tells that a person moved it. A source can report any other record again as another kind.
    /// </summary>
    private static bool IsFolded(StateSpan span) =>
        span.Metadata.IsFromDeviceStatus() || PumpModeSpanKeys.IsOfAFold(span.OriginalId);

    /// <summary>
    /// Whether a Nightscout pull writing over <paramref name="row"/> applies an edit made upstream to a record
    /// write-back may have sent, which keeps the record's own source and so never claims it. The pull writes only
    /// the edits of such a record, never its echoes (<see cref="LegacyWireIdLookups.MaySend"/>).
    /// </summary>
    private static bool EditedUpstream(StateSpanEntity row) =>
        NightscoutPull.IsUnderWay
        && LegacyWireIdLookups.MaySend(row.WriteBackSentFingerprint, row.WrittenLive, row.Source, DataSources.NightscoutConnector);

    /// <summary>
    /// Whether <paramref name="row"/> and <paramref name="span"/> name one data source. An API client's activity
    /// usually names none, and then the writer is not known.
    /// </summary>
    private static bool IsWritersOwn(StateSpanEntity row, StateSpan span) =>
        !string.IsNullOrEmpty(row.Source) && row.Source == span.Source;

    /// <summary>
    /// <paramref name="span"/> with the end it has once it is written over <paramref name="row"/>. One sent as an activity
    /// with no duration keeps the length of the row (<see cref="ActivityStateSpanMapper.EndOfKeptLength"/>), and an exercise
    /// still running, whose activity is read with no duration too, has no end. The writer's own upload of a running exercise
    /// ends it. A motion state lasts until the next one, so it has no length to keep.
    /// </summary>
    private static StateSpan WithKeptLength(StateSpanEntity row, StateSpan span, bool endsRunning, IAuditContext? writer)
    {
        if (!span.SentWithoutLength || span.Category == StateSpanCategory.Motion
            || row.Category is not (nameof(StateSpanCategory.Exercise) or nameof(StateSpanCategory.Illness) or nameof(StateSpanCategory.Travel)))
            return span;

        if (row.EndTimestamp is not { } end)
        {
            return !endsRunning && row.Category == nameof(StateSpanCategory.Exercise) && span.Category == StateSpanCategory.Exercise
                ? span.EndingAt(null)
                : span;
        }

        if (end <= row.StartTimestamp)
            return span;

        // The start a person gave the row stays, whatever the source sends, so the row's end does too.
        var keepsStart = writer.IsSystemWriter() && row.EditedFields?.Contains(nameof(V4RecordBase.Timestamp)) == true;
        return span.EndingAt(
            keepsStart ? end : ActivityStateSpanMapper.EndOfKeptLength(span.StartTimestamp, row.StartTimestamp, end));
    }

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
    /// the answer is built from the span as sent (<see cref="AsSent"/>) and is never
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
    /// The spans <paramref name="rows"/> name as superseders, read past the writer's history clamp when it hides one of
    /// the rows: that row's superseder is hidden too, since it starts where the row ends.
    /// </summary>
    private static Task<Dictionary<Guid, StateSpanEntity>> SupersedersOfAsync(
        NocturneDbContext db, IReadOnlyCollection<StateSpanEntity> rows, HashSet<StateSpanEntity> hidden, CancellationToken ct) =>
        hidden.Count == 0
            ? db.SupersedersAsync(rows, ct)
            : db.WriteWithHistoryClampLiftedAsync(token => db.SupersedersAsync(rows, token), ct);

    private static void RefuseMovedIntoWindow(NocturneDbContext db, IEnumerable<StateSpanEntity> hidden)
    {
        if (AnyInWindow(hidden, db.Clock.GetUtcNow().UtcDateTime))
            throw new HistoryClampRefusalException();
    }

    /// <summary>
    /// Whether the history clamp shows any of <paramref name="rows"/> at <paramref name="now"/>, by the rule of its
    /// policy: a live span still open, or ended at or after the window's start.
    /// </summary>
    internal static bool AnyInWindow(IEnumerable<StateSpanEntity> rows, DateTime now) =>
        rows.Any(row => row.DeletedAt is null && HistoryClamp.Shows(row.EndTimestamp, now));

    /// <summary>
    /// What an upsert answers for a row the clamp hid before the write: the span <paramref name="sent"/> as it
    /// was sent, since nothing the row holds is the writer's to read.
    /// </summary>
    private static StateSpan AsSent(StateSpanEntity row, StateSpan sent)
    {
        var span = StateSpanMapper.ToDomainModel(StateSpanMapper.ToEntity(sent));
        span.RecordId = row.Id;
        return span;
    }

    /// <summary>
    /// Update an existing state span
    /// </summary>
    /// <param name="id">The unique identifier of the span to update.</param>
    /// <param name="stateSpan">The updated state span data.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The updated state span, or null if not found.</returns>
    /// <exception cref="StateSpanEndsBeforeStartException">The edited span would end before it starts.</exception>
    /// <exception cref="DataExclusionWithoutEndException">The edit would leave a data exclusion with no end.</exception>
    public Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => EditByIdAsync(
        id, stateSpan, spans => spans, keepRecordId: false, activity: false, writable: null, origin, cancellationToken);

    /// <inheritdoc />
    public Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => EditByIdAsync(
        id, stateSpan, spans => spans, keepRecordId: false, activity: false, writable, origin, cancellationToken);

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
    /// row id, and settles it with its neighbours as every write does (<see cref="StateSpanSettlement"/>).
    /// </summary>
    /// <param name="id">The span's record id or row id.</param>
    /// <param name="stateSpan">The edited span.</param>
    /// <param name="scope">The spans the edit may address.</param>
    /// <param name="keepRecordId">
    /// Keeps the stored <see cref="StateSpanEntity.LegacyId"/>, the key a resync matches, where the payload
    /// carries no record id (V4) or only the id it was addressed by (V1). The stored
    /// <see cref="StateSpanEntity.Source"/> is kept either way (<see cref="StoredDataSourceExtensions"/>).
    /// </param>
    /// <param name="activity">
    /// Whether the span is mapped from an activity. One with no duration leaves the length as stored
    /// (<see cref="WithKeptLength"/>). It sends a length, stored only when it is positive, so it is not refused. Any
    /// other edit that leaves the span ending before it starts throws <see cref="StateSpanEndsBeforeStartException"/>,
    /// before anything is written.
    /// </param>
    /// <param name="writable">The categories the writer may write a stored span of; null for every one.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The edited span, or null if none of <paramref name="scope"/> has the id, or the one that had it left the scope
    /// before the edit was saved.
    /// </returns>
    private Task<StateSpan?> EditByIdAsync(
        string id,
        StateSpan stateSpan,
        Func<IQueryable<StateSpanEntity>, IQueryable<StateSpanEntity>> scope,
        bool keepRecordId,
        bool activity,
        IReadOnlySet<StateSpanCategory>? writable,
        WriteOrigin origin,
        CancellationToken cancellationToken)
    {
        return AgainAfterAnEditAsync(
            () => EditStoredAsync(id, stateSpan, scope, keepRecordId, activity, writable, origin, cancellationToken));
    }

    private async Task<StateSpan?> EditStoredAsync(
        string id,
        StateSpan stateSpan,
        Func<IQueryable<StateSpanEntity>, IQueryable<StateSpanEntity>> scope,
        bool keepRecordId,
        bool activity,
        IReadOnlySet<StateSpanCategory>? writable,
        WriteOrigin origin,
        CancellationToken cancellationToken)
    {
        AtRecordTime([stateSpan]);
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(scope(db.StateSpans), id, cancellationToken);
        if (entity == null)
            return null;

        var settlement = new StateSpanSettlement(db, [entity], await db.SupersedersAsync([entity], cancellationToken));
        var legacyId = entity.LegacyId;
        if (activity)
            stateSpan = WithKeptLength(entity, stateSpan, endsRunning: false, _auditContext);
        WithheldSpanSources.KeepDisplacedSource(db, entity, stateSpan);
        (stateSpan, var endBy) = PersonEdits.Onto(entity, stateSpan, _auditContext, SpanEndBy.Person);
        var vacated = VacatedBy(entity, stateSpan.Category);
        AsWrittenBy(_auditContext, entity, stateSpan, () =>
        {
            entity.EditKeepingSyncKey(() => StateSpanMapper.UpdateEntity(entity, stateSpan));
            settlement.Take(entity, stateSpan, endBy);
        });
        if (!activity && entity.EndTimestamp is { } end && end < entity.StartTimestamp)
            throw new StateSpanEndsBeforeStartException(entity.StartTimestamp, end);
        if (stateSpan.Category == StateSpanCategory.DataExclusion && entity.EndTimestamp is null)
            throw new DataExclusionWithoutEndException();
        if (keepRecordId)
            entity.LegacyId = legacyId;
        IReadOnlyList<StateSpanEntity> neighbours;
        try
        {
            neighbours = await settlement.SaveAsync(
                cancellationToken,
                beforeSave: activity || writable is not null
                    ? token => LockToWriteAsync(db, [entity.Id], scope, writable, token)
                    : null);
        }
        catch (LeftScopeException)
        {
            return null;
        }

        await PublishAsync(ChangeOf(
            origin, updated: settlement.Wrote(entity) ? [new WrittenSpan(entity, settlement.Answer(entity))] : [],
            deleted: vacated, neighbours: neighbours));
        return db.AsAnswered(entity, settlement.Answer(entity));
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
        return await AgainAfterAnEditAsync(async () =>
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            var entity = await FindByIdAsync(db.StateSpans, id, cancellationToken);

            return entity == null ? [] : await SoftDeleteWithCopiesAsync(db, entity, origin, cancellationToken);
        });
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        return await AgainAfterAnEditAsync(async () =>
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            var entity = await FindByIdAsync(db.StateSpans, id, cancellationToken);

            return entity == null
                ? []
                : await SoftDeleteWithCopiesAsync(
                    db, entity, origin, cancellationToken,
                    token => LockGroupToDeleteAsync(db, entity.Id, spans => spans, writable, token));
        });
    }

    /// <summary>
    /// <see cref="LockToWriteAsync"/> over the span <paramref name="id"/> and its group, so that no copy is moved between
    /// the choice of those that go with it (<see cref="SoftDeleteGroupAsync"/>) and the delete.
    /// </summary>
    private static async Task LockGroupToDeleteAsync(
        NocturneDbContext db, Guid id, Func<IQueryable<StateSpanEntity>, IQueryable<StateSpanEntity>> scope,
        IReadOnlySet<StateSpanCategory>? writable, CancellationToken ct) =>
        await LockToWriteAsync(
            db, [id, .. await DuplicateGroupPrimaries.GroupMatesAsync(db, RecordType.StateSpan, [id], ct)], scope, writable, ct);

    /// <inheritdoc />
    /// <remarks>
    /// The copy is saved as a tracked row, so it is audited, attributed and announced as an unlinked span's delete is.
    /// Its group is locked before its flag is read, since a relink or a repick can hide or show it at any time, and is
    /// given a live primary after (<see cref="DuplicateGroupPrimaries.RepointAwayFromAsync"/>).
    /// </remarks>
    public Task<IReadOnlyList<StateSpan>> WithdrawStateSpanAsync(
        string id,
        StateSpanCategory category,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    ) => AgainAfterAnEditAsync(() => WithdrawStoredAsync(id, category, origin, cancellationToken));

    private async Task<IReadOnlyList<StateSpan>> WithdrawStoredAsync(
        string id, StateSpanCategory category, WriteOrigin origin, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entity = await FindByIdAsync(db.StateSpans, id, cancellationToken);
        if (entity == null)
            return [];

        var reported = category.ToString();
        var (withdrawn, shown, released) = await db.ExecuteInTransactionAsync<
            (IReadOnlyList<StateSpan>, IReadOnlyList<WrittenSpan>, IReadOnlyList<StateSpanEntity>)>(
            async token =>
            {
                await DuplicateGroupPrimaries.LockGroupsOfAsync(db, RecordType.StateSpan, [entity.Id], token);
                try
                {
                    await LockGroupToDeleteAsync(db, entity.Id, spans => spans.Where(s => s.Category == reported), writable: null, token);
                }
                catch (LeftScopeException)
                {
                    return ([], [], []);
                }

                var hidden = await db.StateSpans.AsNoTracking()
                    .Where(s => s.Id == entity.Id)
                    .Select(s => (bool?)s.IsDuplicate)
                    .SingleOrDefaultAsync(token);
                if (hidden is null)
                    return ([], [], []);
                if (hidden is false)
                {
                    var group = await SoftDeleteGroupAsync(db, entity, token);
                    return (group.Deleted, AsStored(group.Promoted), group.Released);
                }

                var deletedAt = db.NowAtStoredPrecision();
                entity.DeletedAt = deletedAt;
                await db.SaveChangesAsync(token);
                var reopened = await db.ReopenSupersededAsync(
                    [entity.Id], StateSpanSupersessionExtensions.ReleaseCause.Deleted, token);
                var repoint = await DuplicateGroupPrimaries.RepointAwayFromAsync(
                    db, RecordType.StateSpan, [entity.Id], deletedAt.AddMilliseconds(1), token);
                return (
                    [StateSpanMapper.ToDomainModel(entity)],
                    AsStored(await StoredAsync(db, repoint.Promoted, token)),
                    await StoredAsync(db, reopened.Keys.Union(repoint.Reidentified), token));
            }, ct: cancellationToken);

        if (withdrawn.Count > 0)
            await PublishAsync(ChangeOf(origin, updated: shown, deleted: withdrawn, neighbours: released));
        return withdrawn;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The span's group links are locked, then its row, the order a delete, a restore and a repick take them in, so
    /// this cannot deadlock with one. An edit holds the row until its audit row is committed, so the read after the
    /// lock sees every edit that reached the row.
    /// </remarks>
    public async Task<bool> EraseWithdrawnAsync(Guid recordId, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await db.ExecuteInTransactionAsync(async token =>
        {
            await DuplicateGroupPrimaries.LockGroupsOfAsync(db, RecordType.StateSpan, [recordId], token);
            if (db.Database.IsNpgsql())
                await db.Database.ExecuteSqlAsync(
                    $"SELECT 1 FROM state_spans WHERE tenant_id = {db.TenantId} AND id = {recordId} FOR UPDATE", token);

            var withdrawn = db.StateSpans.IncludingDeleted().Where(s =>
                s.Id == recordId && s.DeletedAt != null && s.EditedFields == null
                && !EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty));
            if (!await withdrawn.AnyAsync(token)
                || await AuditRowsOf(db, [recordId]).AnyAsync(IsEditByAPerson, token)
                || await db.StateSpans.PurgeAsync(s => s.Id == recordId && s.DeletedAt != null, token) == 0)
                return false;

            await TombstoneStore.RecordErasureAsync(
                db, typeof(StateSpanEntity), [recordId], db.NowAtStoredPrecision(), token);
            await db.SaveChangesAsync(token);
            return true;
        }, ct: cancellationToken);
    }

    private static IQueryable<MutationAuditLogEntity> AuditRowsOf(NocturneDbContext db, Guid[] spanIds)
    {
        var name = MutationAuditInterceptor.EntityName(typeof(StateSpanEntity));
        return db.MutationAuditLog.Where(a => a.EntityType == name && a.EntityId != null && spanIds.Contains(a.EntityId.Value));
    }

    /// <summary>
    /// The audit rows a person's own change of a span leaves. An uploader's row names an actor too, and its upload can
    /// end a span, so the two are told apart by the endpoint: a person changes a span only through the state span
    /// routes. A row with no endpoint counts as a person's, since an erasure cannot be undone.
    /// </summary>
    private static readonly Expression<Func<MutationAuditLogEntity, bool>> IsEditByAPerson = a =>
        a.Action == "update" && (a.Endpoint == null || a.Endpoint.ToLower().Contains("/state-spans"));

    /// <summary>
    /// Those of <paramref name="spanIds"/> whose category a person changed. An uploader can change the type of its own
    /// treatment, so a category that differs from the one sent does not tell who set it. The audit log does, for as long
    /// as the tenant keeps it, and on the span of a connector its mark does for good (<see cref="PersonEdits"/>). One moved
    /// back counts, other than in <see cref="InACategoryOfAPersonAsync"/>: the person chose that category too.
    /// </summary>
    private static async Task<HashSet<Guid>> MovedByAPersonAsync(NocturneDbContext db, Guid[] spanIds, CancellationToken ct)
    {
        if (spanIds.Length == 0)
            return [];

        var edits = await AuditRowsOf(db, spanIds).AsNoTracking()
            .Where(IsEditByAPerson)
            .Select(a => new { a.EntityId, a.ChangesJson })
            .ToListAsync(ct);
        return
        [
            .. edits.Where(a => Changes(a.ChangesJson, nameof(StateSpanEntity.Category)))
                .Select(a => a.EntityId!.Value),
        ];
    }

    /// <summary>
    /// Those of <paramref name="spanIds"/> that are in a category a person gave them, and not back in the one their
    /// source gave, which is what the oldest change in the audit log replaced. Where the log no longer holds any, the mark of
    /// a connector's span stands for it, and one moved back reads as moved: the mark does not say from where.
    /// </summary>
    internal static async Task<HashSet<Guid>> InACategoryOfAPersonAsync(NocturneDbContext db, Guid[] spanIds, CancellationToken ct)
    {
        if (spanIds.Length == 0)
            return [];

        var rows = await db.StateSpans.AsNoTracking().Where(s => spanIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Category, s.EditedFields }).ToListAsync(ct);
        var edits = await AuditRowsOf(db, spanIds).AsNoTracking()
            .Where(IsEditByAPerson)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new { a.EntityId, a.ChangesJson })
            .ToListAsync(ct);
        var given = new Dictionary<Guid, string>();
        foreach (var edit in edits)
        {
            if (OldOf(edit.ChangesJson, nameof(StateSpanEntity.Category)) is { } category)
                given.TryAdd(edit.EntityId!.Value, category);
        }

        return
        [
            .. rows.Where(row => given.TryGetValue(row.Id, out var source)
                    ? source != row.Category
                    : row.EditedFields?.Contains(nameof(StateSpan.Category)) == true)
                .Select(row => row.Id),
        ];
    }

    /// <summary>What <paramref name="column"/> was before the audited <paramref name="changes"/>, or null when they do not name it.</summary>
    private static string? OldOf(string? changes, string column) =>
        changes is not null && (JsonNode.Parse(changes) as JsonObject)?[column] is JsonObject change && change["old"] is JsonValue old
            && old.TryGetValue<string>(out var text) ? text : null;

    private async Task<IReadOnlyList<StateSpan>> SoftDeleteWithCopiesAsync(
        NocturneDbContext db, StateSpanEntity entity, WriteOrigin origin, CancellationToken cancellationToken,
        Func<CancellationToken, Task>? check = null)
    {
        var (deleted, promoted, released) = await db.ExecuteInTransactionAsync(
            async token =>
            {
                if (check is not null)
                {
                    // The links before the rows, the order every delete, restore and repick takes them in.
                    await DuplicateGroupPrimaries.LockGroupsOfAsync(db, RecordType.StateSpan, [entity.Id], token);
                    await check(token);
                }

                return await SoftDeleteGroupAsync(db, entity, token);
            }, ct: cancellationToken);
        if (deleted.Count > 0)
            await PublishAsync(ChangeOf(origin, updated: AsStored(promoted), deleted: deleted, neighbours: released));
        return deleted;
    }

    /// <summary>
    /// Soft-deletes <paramref name="entity"/> with its group's other copies, in the caller's transaction. Spans are
    /// linked within one category, so one an edit gave another category since is no copy: it stays, and is shown.
    /// </summary>
    /// <returns>
    /// The spans deleted, <paramref name="entity"/> first, the spans of its group now shown in their place, and the
    /// live spans they had ended, as released.
    /// </returns>
    private static async Task<(IReadOnlyList<StateSpan> Deleted, IReadOnlyList<StateSpanEntity> Promoted, IReadOnlyList<StateSpanEntity> Released)> SoftDeleteGroupAsync(
        NocturneDbContext db, StateSpanEntity entity, CancellationToken ct)
    {
        var (saved, copies, copyIds, _) = await DuplicateGroupPrimaries.SoftDeleteAsync(
            db, entity, RecordType.StateSpan, ct, stillCopy: s => s.Category == entity.Category);
        if (saved == 0)
            return ([], [], []);

        Guid[] deletedIds = [entity.Id, .. copyIds];
        var reopened = await db.ReopenSupersededAsync(
            deletedIds, StateSpanSupersessionExtensions.ReleaseCause.Deleted, ct);
        var mates = await DuplicateGroupPrimaries.GroupMatesAsync(db, RecordType.StateSpan, deletedIds, ct);
        // A group deleted whole keeps its primary, which a restore shows again.
        var repoint = (await DuplicateGroupPrimaries.LiveIdsAsync(db, RecordType.StateSpan, mates, ct)).Count == 0
            ? GroupRepoint.None
            : await DuplicateGroupPrimaries.RepointAwayFromAsync(
                db, RecordType.StateSpan, deletedIds, entity.DeletedAt!.Value.AddMilliseconds(1), ct);
        return (
            [StateSpanMapper.ToDomainModel(entity), .. copies.Select(StateSpanMapper.ToDomainModel)],
            await StoredAsync(db, repoint.Promoted, ct),
            await StoredAsync(db, reopened.Keys.Union(repoint.Reidentified), ct));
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
                    || p.Span.LegacyId!.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix))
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
            SELECT * FROM state_spans WHERE id = ANY(ARRAY(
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
                   OR line.next_start < coalesce(line.end_timestamp, 'infinity')))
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
                return AsStored(written);
            },
            detachBeforeEachAttempt: _ => true,
            ct: cancellationToken);
        if (restored.Count > 0)
            await PublishAsync(ChangeOf(origin, updated: restored));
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
        && SentDuration.EndOf(span.StartTimestamp.ToMills(), minutes) is { } end
            ? end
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
            await PublishAsync(ChangeOf(origin, deleted: announced));
        return deleted;
    }

    /// <inheritdoc />
    /// <remarks>
    /// One transaction, so no failure leaves a span ended without the one opened after it, or a span opened without
    /// what its replaced row held. The locks it takes are on the rows it writes, the neighbours the settle changes
    /// included. The duplicate links of the spans added are written after it, as after any upsert, and before anything
    /// is announced: a rebuild run again finds the spans stored and links nothing.
    /// </remarks>
    public Task WriteRefoldedPumpModeSpansAsync(
        IReadOnlyList<StateSpan> changed,
        IReadOnlyList<StateSpan> opened,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default) =>
        AgainAfterAnEditAsync(() => WriteRefoldedAsync(changed, opened, origin, spans, cancellationToken));

    private async Task<bool> WriteRefoldedAsync(
        IReadOnlyList<StateSpan> changed, IReadOnlyList<StateSpan> opened, WriteOrigin origin, PumpFoldSpans spans,
        CancellationToken cancellationToken)
    {
        if (changed.Count == 0 && opened.Count == 0)
            return false;

        var arrivals = opened.Where(s => !string.IsNullOrEmpty(s.OriginalId) && s.CreatedAt is not null)
            .GroupBy(s => s.OriginalId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(s => s.CreatedAt!.Value), StringComparer.Ordinal);
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        using var untold = UntoldGroups.Watch(origin);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var (update, upsert, carried) = await db.ExecuteInTransactionAsync(async token =>
        {
            var update = await UpdateBatchAsync(db, changed, token);
            // Each write reads the rows as the one before it stored them, the ends its settle wrote in SQL included.
            db.ChangeTracker.Clear();
            var upsert = opened.Count == 0 ? null : await UpsertBatchAsync(
                db, opened, keyed: false, activities: false, keepsMetadata: true, token);
            db.ChangeTracker.Clear();
            var added = upsert?.Inserted.Select(s => s.Id).ToHashSet() ?? [];
            var carried = await CarryAsync(db, arrivals, added, spans, token);
            return (update, upsert, carried);
        }, (attempt, token) => db.AnyLandedAsync(attempt.upsert?.Inserted ?? [], token), ct: cancellationToken);

        if (upsert is not null)
            await LinkAndPublishAsync(db, upsert, origin, cancellationToken);
        if (update.Read)
            await PublishAsync(update.Change(origin));
        if (carried.Count > 0)
            await PublishAsync(ChangeOf(origin, updated: carried));
        return true;
    }

    /// <inheritdoc />
    public async Task<int> CarryPumpModeSpansAsync(
        IReadOnlyDictionary<string, DateTime> opened,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default)
    {
        if (opened.Count == 0)
            return 0;

        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var carried = await db.ExecuteInTransactionAsync(
            token => CarryAsync(db, opened, new HashSet<Guid>(), spans, token), ct: cancellationToken);
        if (carried.Count > 0)
            await PublishAsync(ChangeOf(origin, updated: carried));
        return carried.Count;
    }

    /// <inheritdoc />
    public async Task<int> CarryPumpModeSpansFromAsync(
        DateTime from,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var carried = await db.ExecuteInTransactionAsync(
            async token => await CarryAsync(db, await UncarriedFromAsync(db, from, spans, token), new HashSet<Guid>(), spans, token),
            ct: cancellationToken);
        if (carried.Count > 0)
            await PublishAsync(ChangeOf(origin, updated: carried));
        return carried.Count;
    }

    /// <summary>
    /// The keys of the <see cref="KeyedToRecordsFrom"/> spans dated later than their record arrived, each with that
    /// arrival. One join for each form a key takes, so that each compares two columns.
    /// </summary>
    /// <remarks>
    /// Two events that hold one uuid in two cases, which the legacy id backfill job resolves, both match its span, and
    /// the earlier arrival is taken even when the later event opened the span.
    /// </remarks>
    private static async Task<Dictionary<string, DateTime>> UncarriedFromAsync(
        NocturneDbContext db, DateTime from, PumpFoldSpans which, CancellationToken ct)
    {
        const string suspend = nameof(DeviceEventType.PumpSuspend);
        var live = Refolded(db.StateSpans.AsNoTracking(), which);
        var snapshots = db.PumpSnapshots.AsNoTracking().Where(p => p.Timestamp >= from);
        var suspends = db.DeviceEvents.AsNoTracking()
            .Where(e => e.Timestamp >= from && e.EventType == suspend)
            .Where(DeviceEventRepository.ReadByTheSuspensionFold);
        var uuids = suspends.Where(e => Regex.IsMatch(e.LegacyId!, LegacyIdCase.UuidShapedPattern));
        var arrivals = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        await AddAsync(live.Join(snapshots, s => s.LegacyId!, p => PumpSuspensionSpanKeys.StatusPrefix + p.Id.ToString(),
            (s, p) => new SpanArrival { Key = s.LegacyId!, StoredAt = s.CreatedAt, ArrivedAt = p.SysCreatedAt }));
        await AddAsync(live.Join(suspends, s => s.LegacyId!, e => PumpSuspensionSpanKeys.DeviceEventPrefix + e.LegacyId,
            (s, e) => new SpanArrival { Key = s.LegacyId!, StoredAt = s.CreatedAt, ArrivedAt = e.SysCreatedAt }));
        await AddAsync(live.Join(uuids, s => s.LegacyId!, e => PumpSuspensionSpanKeys.DeviceEventPrefix + e.LegacyId!.ToLower(),
            (s, e) => new SpanArrival { Key = s.LegacyId!, StoredAt = s.CreatedAt, ArrivedAt = e.SysCreatedAt }));
        await AddAsync(live.Join(uuids, s => s.LegacyId!, e => PumpSuspensionSpanKeys.DeviceEventPrefix + e.LegacyId!.ToUpper(),
            (s, e) => new SpanArrival { Key = s.LegacyId!, StoredAt = s.CreatedAt, ArrivedAt = e.SysCreatedAt }));
        if (which == PumpFoldSpans.SuspensionsAndLoopModes)
        {
            await AddAsync(live.Join(snapshots, s => s.LegacyId!, p => PumpModeSpanKeys.Prefix + p.Id.ToString(),
                (s, p) => new SpanArrival { Key = s.LegacyId!, StoredAt = s.CreatedAt, ArrivedAt = p.SysCreatedAt }));
        }

        return arrivals;

        async Task AddAsync(IQueryable<SpanArrival> keyed)
        {
            foreach (var span in await keyed.Where(s => s.StoredAt > s.ArrivedAt).ToListAsync(ct))
            {
                arrivals[span.Key] = arrivals.TryGetValue(span.Key, out var arrived)
                    ? TimeBounds.Earlier(arrived, span.ArrivedAt)
                    : span.ArrivedAt;
            }
        }
    }

    /// <summary>A live span with when the store dated it and when the record that opened it arrived.</summary>
    private sealed class SpanArrival
    {
        public required string Key { get; init; }
        public required DateTime StoredAt { get; init; }
        public required DateTime ArrivedAt { get; init; }
    }

    /// <summary>
    /// The write of <see cref="CarryPumpModeSpansAsync"/>, in the caller's transaction, not announced. A span of
    /// <paramref name="added"/>, the rows the transaction added, is carried whatever its date.
    /// </summary>
    private static async Task<IReadOnlyList<WrittenSpan>> CarryAsync(
        NocturneDbContext db, IReadOnlyDictionary<string, DateTime> opened, IReadOnlySet<Guid> added,
        PumpFoldSpans spans, CancellationToken token)
    {
        string[] keys = [.. opened.Keys.Where(k =>
            k.StartsWith(PumpSuspensionSpanKeys.StatusPrefix, StringComparison.Ordinal)
            || k.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix, StringComparison.Ordinal)
            || (spans == PumpFoldSpans.SuspensionsAndLoopModes && k.StartsWith(PumpModeSpanKeys.Prefix, StringComparison.Ordinal)))];
        if (keys.Length == 0)
            return [];

        var keyOf = KeysByForm(keys);
        string[] forms = [.. keyOf.Keys];
        await db.PlanForEachArrayAsync(forms.Length, token);
        var refolded = await Refolded(db.StateSpans, spans).Where(s => forms.Contains(s.LegacyId!)).ToListAsync(token);
        var uncarried = refolded.Where(s => added.Contains(s.Id) || s.CreatedAt > opened[keyOf[s.LegacyId!]]).ToList();
        if (uncarried.Count == 0)
            return [];

        var deleted = await DeletedRowsAsync(db, [.. uncarried.Select(s => keyOf[s.LegacyId!])], token);
        List<StateSpanEntity> written = [];
        foreach (var span in uncarried)
        {
            var key = keyOf[span.LegacyId!];
            var arrived = opened[key];
            var metadata = deleted.TryGetValue(key, out var rows)
                ? WithMetadataOfReplaced(span.MetadataJson, rows, arrived)
                : span.MetadataJson;
            if (arrived >= span.CreatedAt && metadata == span.MetadataJson)
                continue;

            span.CreatedAt = TimeBounds.Earlier(arrived, span.CreatedAt);
            span.MetadataJson = metadata;
            written.Add(span);
        }

        if (written.Count > 0)
            await db.SaveChangesAsync(token);
        return AsStored(written);
    }

    /// <summary>
    /// <paramref name="metadata"/> with what the replaced <paramref name="rows"/>, latest first, held: those of the
    /// latest, and of the one before it while a row was itself never carried, its date later than
    /// <paramref name="arrived"/>. An upload can open a span between a reset and a second one that replaces it.
    /// </summary>
    /// <remarks>
    /// The one before is read only when it is not dated before the record arrived: a row that is was opened by an
    /// earlier record sent under the same id and deleted with it, and says nothing about this one.
    /// </remarks>
    private static string? WithMetadataOfReplaced(string? metadata, IReadOnlyList<ReplacedRow> rows, DateTime arrived)
    {
        metadata = WithMetadataOf(metadata, rows[0].MetadataJson);
        for (var i = 1; i < rows.Count && rows[i - 1].CreatedAt > arrived && rows[i].CreatedAt >= arrived; i++)
            metadata = WithMetadataOf(metadata, rows[i].MetadataJson);

        return metadata;
    }

    /// <inheritdoc />
    public async Task<(DateTime Start, DateTime? End, bool Expired)?> GetResetPumpModeSpanAsync(
        string key, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return (await DeletedRowsAsync(db, [key], cancellationToken)).TryGetValue(key, out var rows)
            ? (rows[0].Start, rows[0].End, Expired(rows[0].End, rows[0].MetadataJson))
            : null;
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
            List<WrittenSpan> endedSpans = [];
            var open = await KeyedToRecordsFrom(db, from, spans).Where(s => s.EndTimestamp == null).ToListAsync(token);
            while (open.Count > 0)
            {
                string[] keys = [.. open.Select(s => s.LegacyId!)];
                await db.PlanForEachArrayAsync(keys.Length, token);
                var deleted = await DeletedRowsAsync(db, keys, token);
                var closed = new List<StateSpanEntity>();
                foreach (var span in open)
                {
                    if (!deleted.TryGetValue(span.LegacyId!, out var rows) || rows[0].End is not { } end)
                        continue;
                    if (moveWithStart)
                        end += span.StartTimestamp - rows[0].Start;
                    if (end >= span.StartTimestamp)
                    {
                        (span.EndTimestamp, span.SupersededById) = (end, null);
                        if (Expired(rows[0].End, rows[0].MetadataJson))
                            span.MetadataJson = WithExpiredEnd(span.MetadataJson, end);
                        closed.Add(span);
                    }
                }

                if (closed.Count == 0)
                    break;

                await db.SaveChangesAsync(token);
                endedSpans.AddRange(AsStored(closed));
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
            await PublishAsync(ChangeOf(origin, updated: ended));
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
            || s.LegacyId!.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix))!;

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
    /// snapshot, or a Pump Suspend device event the suspension fold reads.
    /// </summary>
    private static IQueryable<StateSpanEntity> KeyedToRecordsFrom(NocturneDbContext db, DateTime from, PumpFoldSpans which)
    {
        const string suspend = nameof(DeviceEventType.PumpSuspend);
        var snapshots = db.PumpSnapshots.Where(p => p.Timestamp >= from);
        var statuses = snapshots.Select(p => PumpSuspensionSpanKeys.StatusPrefix + p.Id.ToString());
        var suspends = db.DeviceEvents
            .Where(e => e.Timestamp >= from && e.EventType == suspend)
            .Where(DeviceEventRepository.ReadByTheSuspensionFold);
        var events = suspends.Select(e => PumpSuspensionSpanKeys.DeviceEventPrefix + e.LegacyId);
        // Either side may not be lower-cased yet; in memory, PumpSuspensionSpanKeys.LookupForms.
        var uuids = suspends.Where(e => Regex.IsMatch(e.LegacyId!, LegacyIdCase.UuidShapedPattern));
        var lowerUuids = uuids.Select(e => PumpSuspensionSpanKeys.DeviceEventPrefix + e.LegacyId!.ToLower());
        var upperUuids = uuids.Select(e => PumpSuspensionSpanKeys.DeviceEventPrefix + e.LegacyId!.ToUpper());
        if (which == PumpFoldSpans.Suspensions)
        {
            return Refolded(db.StateSpans, which)
                .Where(s => statuses.Contains(s.LegacyId!) || events.Contains(s.LegacyId!)
                    || lowerUuids.Contains(s.LegacyId!) || upperUuids.Contains(s.LegacyId!));
        }

        var modes = snapshots.Select(p => PumpModeSpanKeys.Prefix + p.Id.ToString());
        return Refolded(db.StateSpans, which)
            .Where(s => statuses.Contains(s.LegacyId!) || events.Contains(s.LegacyId!)
                || lowerUuids.Contains(s.LegacyId!) || upperUuids.Contains(s.LegacyId!) || modes.Contains(s.LegacyId!));
    }

    /// <summary>What a row the system deleted held, and when the store dated it.</summary>
    private sealed record ReplacedRow(DateTime Start, DateTime? End, string? MetadataJson, DateTime CreatedAt);

    /// <summary>The rows the system deleted under each of <paramref name="keys"/>, latest deleted first.</summary>
    private static async Task<Dictionary<string, List<ReplacedRow>>> DeletedRowsAsync(
        NocturneDbContext db, string[] keys, CancellationToken ct)
    {
        var keyOf = KeysByForm(keys);
        string[] forms = [.. keyOf.Keys];
        return (await db.StateSpans.IncludingDeleted().AsNoTracking()
                .Where(s => s.DeletedAt != null
                    && !EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty)
                    && forms.Contains(s.LegacyId!))
                .Select(s => new { s.LegacyId, s.DeletedAt, s.StartTimestamp, s.EndTimestamp, s.MetadataJson, s.CreatedAt })
                .ToListAsync(ct))
            .GroupBy(s => keyOf[s.LegacyId!], StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(s => s.DeletedAt)
                    .Select(s => new ReplacedRow(s.StartTimestamp, s.EndTimestamp, s.MetadataJson, s.CreatedAt))
                    .ToList(),
                StringComparer.Ordinal);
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
        if (metadata is null)
            return carried;

        var merged = JsonNode.Parse(metadata) as JsonObject ?? new JsonObject();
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

    /// <summary>Whether a span with <paramref name="end"/> and <paramref name="metadata"/> is one <see cref="StateSpanMetadataExtensions.EndedByExpiry"/>.</summary>
    private static bool Expired(DateTime? end, string? metadata) => SpanWith(end, metadata).EndedByExpiry();

    /// <summary><paramref name="metadata"/> that says the span expired at <paramref name="end"/>.</summary>
    private static string WithExpiredEnd(string? metadata, DateTime end)
    {
        var span = SpanWith(end, metadata);
        span.MarkExpired();
        return JsonSerializer.Serialize(span.Metadata);
    }

    private static StateSpan SpanWith(DateTime? end, string? metadata) => new()
    {
        EndTimestamp = end,
        Metadata = MapperHelpers.DeserializeJson<Dictionary<string, object>>(metadata),
    };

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
    public async Task<IReadOnlySet<string>> GetDeletedPumpSuspensionsAsync(
        IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return await UserDeletedKeysAsync(db, keys, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<(IReadOnlyList<string> Keys, (DateTime Start, Guid Id)? Last)> GetUnsupportedPumpSuspensionsAsync(
        (DateTime Start, Guid Id)? after, int count, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var suspensions = PumpSuspensions(db.StateSpans.AsNoTracking());
        if (after is var (start, id))
            suspensions = suspensions.Where(s => s.StartTimestamp > start || (s.StartTimestamp == start && s.Id > id));
        var page = await suspensions.OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id).Take(count)
            .Select(s => new { s.Id, Key = s.LegacyId!, s.StartTimestamp })
            .ToListAsync(cancellationToken);
        if (page.Count == 0)
            return ([], null);

        Guid[] ids = [.. page.Select(s => s.Id)];
        var edited = await db.ReadPlannedForAsync(ids.Length, token => AuditRowsOf(db, ids)
            .Where(IsEditByAPerson).Select(a => a.EntityId!.Value).ToHashSetAsync(token), cancellationToken);
        var unedited = page.Where(s => !edited.Contains(s.Id)).ToList();

        var statuses = unedited.Where(s => s.Key.StartsWith(PumpSuspensionSpanKeys.StatusPrefix, StringComparison.Ordinal))
            .Select(s => (s.Key, s.StartTimestamp, Opener: Guid.TryParse(s.Key[PumpSuspensionSpanKeys.StatusPrefix.Length..], out var opener) ? opener : Guid.Empty))
            .ToList();
        Guid[] openers = [.. statuses.Select(s => s.Opener)];
        var gone = await db.ReadPlannedForAsync(openers.Length, token => DeletedAloneAsync(db, openers, token), cancellationToken);
        var unsupported = new List<string>();
        foreach (var (key, at, opener) in statuses.Where(s => gone.ContainsKey(s.Opener)))
        {
            if (await AnyStatusAsync(gone[opener], at.AddDays(-1), at) && await AnyStatusAsync(gone[opener], at.AddMilliseconds(1), at.AddDays(1)))
                unsupported.Add(key);
        }

        var suspends = unedited.Where(s => s.Key.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix, StringComparison.Ordinal))
            .Select(s => (s.Key, Event: LegacyIdCase.Stored(s.Key[PumpSuspensionSpanKeys.DeviceEventPrefix.Length..])!))
            .ToList();
        var forms = LegacyIdCase.LookupForms(suspends.Select(s => s.Event));
        const string suspend = nameof(DeviceEventType.PumpSuspend);
        var events = (await db.ReadPlannedForAsync(forms.Length, token => db.DeviceEvents.IncludingDeleted().AsNoTracking()
                .Where(DeviceEventRepository.ReadByTheSuspensionFold)
                .Where(e => forms.Contains(e.LegacyId!))
                .Select(e => new { e.LegacyId, Suspends = e.DeletedAt == null && e.EventType == suspend })
                .ToListAsync(token), cancellationToken))
            .ToLookup(e => LegacyIdCase.Stored(e.LegacyId)!, e => e.Suspends, StringComparer.Ordinal);
        unsupported.AddRange(suspends.Where(s => events[s.Event].Any() && !events[s.Event].Any(held => held)).Select(s => s.Key));

        return (unsupported, page.Count < count ? null : (page[^1].StartTimestamp, page[^1].Id));

        Task<bool> AnyStatusAsync(string? device, DateTime from, DateTime until) =>
            db.PumpSnapshots.AsNoTracking().AnyAsync(p => p.Device == device && p.Timestamp >= from && p.Timestamp < until, cancellationToken);
    }

    /// <summary>
    /// The pump snapshots among <paramref name="ids"/> that a person or an app deleted, with their device, less those the audit
    /// log says a delete of many device statuses by a query took.
    /// </summary>
    private static async Task<Dictionary<Guid, string?>> DeletedAloneAsync(NocturneDbContext db, Guid[] ids, CancellationToken ct)
    {
        var name = MutationAuditInterceptor.EntityName(typeof(PumpSnapshotEntity));
        return await db.PumpSnapshots.IncludingDeleted().AsNoTracking()
                .Where(p => p.DeletedAt != null && EF.Property<bool>(p, NocturneDbContext.DeletedByUserProperty) && ids.Contains(p.Id))
                .Where(p => !db.MutationAuditLog.Any(a => a.EntityType == name && a.EntityId == p.Id && a.Action == "delete"
                    && (a.Endpoint!.ToLower().EndsWith("/devicestatus") || a.Endpoint.ToLower().EndsWith("/devicestatus.json")
                        || a.Endpoint.ToLower().EndsWith("/devicestatus/*"))))
                .ToDictionaryAsync(p => p.Id, p => (string?)p.Device, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RestoredPumpSuspension>> RestoreEditedPumpSuspensionsAsync(
        IReadOnlyCollection<string> keys, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        const string category = nameof(StateSpanCategory.PumpMode);
        var keyOf = KeysByForm(keys);
        string[] forms = [.. keyOf.Keys];
        Dictionary<Guid, bool> edited;
        await using (var db = await _contexts.CreateAsync(cancellationToken))
        {
            var rows = await db.StateSpans.IncludingDeleted().AsNoTracking()
                .Where(s => s.Category == category && forms.Contains(s.LegacyId!))
                .Select(s => new { s.Id, s.LegacyId, s.DeletedAt, ByUser = EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty) })
                .ToListAsync(cancellationToken);
            Guid[] last = [.. rows.GroupBy(s => keyOf[s.LegacyId!], StringComparer.Ordinal)
                .Where(g => !g.Any(s => s.DeletedAt is null || s.ByUser))
                .Select(g => g.MaxBy(s => s.DeletedAt)!.Id)];
            edited = last.Length == 0
                ? []
                : await EditedByAPersonAsync(db, last, cancellationToken);
        }

        if (edited.Count == 0)
            return [];

        var restored = await BulkRestoreAsync(edited.Keys, origin, cancellationToken);
        return [.. restored.Restored.Where(s => s.RecordId is not null).Select(s => new RestoredPumpSuspension(s, edited[s.RecordId!.Value]))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<Guid>> GetEndedByAPersonAsync(
        IReadOnlyCollection<Guid> recordIds, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var edited = await EditedByAPersonAsync(db, [.. recordIds], cancellationToken);
        return edited.Where(e => e.Value).Select(e => e.Key).ToHashSet();
    }

    /// <summary>Those of <paramref name="spanIds"/> a person edited, and whether they changed the end.</summary>
    private static async Task<Dictionary<Guid, bool>> EditedByAPersonAsync(
        NocturneDbContext db, Guid[] spanIds, CancellationToken ct) =>
        (await AuditRowsOf(db, spanIds).AsNoTracking().Where(IsEditByAPerson)
            .Select(a => new { a.EntityId, a.ChangesJson }).ToListAsync(ct))
        .GroupBy(a => a.EntityId!.Value)
        .ToDictionary(g => g.Key, g => g.Any(a => Changes(a.ChangesJson, nameof(StateSpanEntity.EndTimestamp))));

    /// <summary>Whether the audited <paramref name="changes"/> name <paramref name="column"/>.</summary>
    private static bool Changes(string? changes, string column) =>
        changes is not null && (JsonNode.Parse(changes) as JsonObject)?.ContainsKey(column) == true;

    /// <inheritdoc />
    public async Task<bool> IsPumpSuspensionCorrectedAsync(
        IReadOnlyCollection<string> statusKeys, DateTime from, DateTime through, DateTime openSince, DateTime since,
        CancellationToken cancellationToken = default)
    {
        const string category = nameof(StateSpanCategory.PumpMode);
        string[] keys = [.. statusKeys];
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if ((await db.HeldKeysAsync<StateSpanEntity>(RecreationBlockKind.LegacyId, keys, cancellationToken)).Count > 0)
            return true;

        var name = MutationAuditInterceptor.EntityName(typeof(StateSpanEntity));
        var edits = db.MutationAuditLog.Where(a => a.EntityType == name && a.CreatedAt >= since).Where(IsEditByAPerson);
        return await db.WriteWithHistoryClampLiftedAsync(
            lifted => db.ReadPlannedForAsync(keys.Length, token => db.StateSpans.IncludingDeleted().AsNoTracking()
                .Where(s => s.Category == category)
                .Where(s => keys.Contains(s.LegacyId!)
                    || (s.LegacyId!.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix) && s.StartTimestamp <= through
                        && (s.EndTimestamp == null ? s.StartTimestamp >= openSince : s.EndTimestamp > from)))
                .WhereBlocksSpanRecreation()
                .AnyAsync(s => s.DeletedAt >= since
                    || (s.DeletedAt == null && s.EndTimestamp != null && edits.Any(a => a.EntityId == s.Id)), token), lifted),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> GetDeletedOverridesAsync(
        IReadOnlyCollection<string?> sources, DateTime from, DateTime through, int around,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var live = FoldRows(db, StateSpanCategory.Override);
        var deleted = FoldRows(db, StateSpanCategory.Override, db.UserTombstones<StateSpanEntity>());
        var unfollowed = deleted.Where(s => !live.Any(l =>
            l.Source == s.Source && l.StartTimestamp > s.StartTimestamp && l.StartTimestamp <= from));
        var query = unfollowed.OverlapsWindow(
            s => s.StartTimestamp, s => s.EndTimestamp, from, through, open: OpenSpanRule.AlwaysRead);
        foreach (var source in sources.Select(StateSpan.StoredSource).Distinct())
        {
            query = query
                .Concat(unfollowed.Where(s => s.Source == source && s.StartTimestamp <= from)
                    .OrderByDescending(s => s.StartTimestamp).ThenBy(s => s.Id).Take(around))
                .Concat(deleted.Where(s => s.Source == source && s.StartTimestamp > through)
                    .OrderBy(s => s.StartTimestamp).ThenBy(s => s.Id).Take(around));
        }

        var rows = await db.WriteWithHistoryClampLiftedAsync(token => query.ToListAsync(token), cancellationToken);
        return [.. rows.DistinctBy(s => s.Id).Select(StateSpanMapper.ToDomainModel)];
    }

    /// <summary>Those of <paramref name="keys"/> a person's delete holds, of a row or of one since erased.</summary>
    private static async Task<IReadOnlySet<string>> UserDeletedKeysAsync(
        NocturneDbContext db, IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var keyOf = KeysByForm(keys);
        string[] forms = [.. keyOf.Keys];
        var deleted = await db.WriteWithHistoryClampLiftedAsync(
            lifted => db.ReadPlannedForAsync(forms.Length, token => db.UserTombstones<StateSpanEntity>()
                .WhereCategoryIsCurrent()
                .Where(s => forms.Contains(s.LegacyId!))
                .Select(s => s.LegacyId!)
                .ToListAsync(token), lifted),
            ct);
        var erased = await db.HeldKeysAsync<StateSpanEntity>(RecreationBlockKind.LegacyId, forms, ct);
        return deleted.Concat(erased).Select(form => keyOf[form]).ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetTakenKeysAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var forms = LegacyIdCase.LookupForms(originalIds);
        var taken = await db.ReadPlannedForAsync(forms.Length, token => db.StateSpans.IncludingDeleted().AsNoTracking()
            .Where(s => s.LegacyId != null && forms.Contains(s.LegacyId)
                && (s.DeletedAt == null || EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty)))
            .Select(s => s.LegacyId)
            .ToListAsync(token), cancellationToken);
        var erased = await db.HeldKeysAsync<StateSpanEntity>(RecreationBlockKind.LegacyId, forms, cancellationToken);
        return taken.Concat(erased).Select(LegacyIdCase.Stored).OfType<string>().ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeletedStatusOverride>> GetDeletedStatusOverridesAsync(
        IReadOnlyCollection<StoredTombstone> snapshots,
        CancellationToken cancellationToken = default)
    {
        if (snapshots.Count == 0)
            return [];

        Guid[] ids = [.. snapshots.Select(t => t.Id)];
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var rows = await StatusOverrideSpans.ReadSnapshotRowsAsync(
            db.ApsSnapshots.IncludingDeleted().Where(e => e.DeletedAt != null && ids.Contains(e.Id)),
            db.PumpSnapshots.IncludingDeleted().Where(e => e.DeletedAt != null && ids.Contains(e.Id)),
            db.UploaderSnapshots.IncludingDeleted().Where(e => e.DeletedAt != null && ids.Contains(e.Id)),
            cancellationToken);
        if (rows.Count == 0)
            return [];

        const string category = nameof(StateSpanCategory.Override);
        var forms = LegacyIdCase.LookupForms(rows.Select(r => r.Key).Distinct());
        var spans = await db.StateSpans.IncludingDeleted().AsNoTracking()
            .Where(s => s.DeletedAt != null && s.Category == category && s.LegacyId != null && forms.Contains(s.LegacyId))
            .Select(s => new { Row = s, ByUser = EF.Property<bool>(s, NocturneDbContext.DeletedByUserProperty) })
            .ToListAsync(cancellationToken);

        Guid[] withdrawn = [.. spans.Where(s => !s.ByUser).Select(s => s.Row.Id)];
        HashSet<Guid> edited = withdrawn.Length == 0
            ? []
            : await AuditRowsOf(db, withdrawn).Where(IsEditByAPerson)
                .Select(a => a.EntityId!.Value)
                .ToHashSetAsync(cancellationToken);

        var table = db.Model.FindEntityType(typeof(StateSpanEntity))!.GetTableName()!;
        var found = new List<DeletedStatusOverride>();
        foreach (var deleted in spans.Where(s => !edited.Contains(s.Row.Id)))
        {
            var span = StateSpanMapper.ToDomainModel(deleted.Row);
            if (span.IsOpenedByOneOf(rows, out var sent))
                found.Add(new DeletedStatusOverride(
                    new StoredTombstone(table, deleted.Row.Id, CorrelationId: null, deleted.ByUser), span, sent));
        }

        return found;
    }

    /// <inheritdoc />
    public async Task<StateSpan> RestoreAsync(
        Guid id, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        var restored = await RestoreGroupsAsync(
            (db, token) => db.RestoreDeletedGroupAsync<StateSpanEntity>(id, nameof(StateSpan), token), origin, cancellationToken);
        return restored.Restored[0];
    }

    /// <inheritdoc />
    public Task<BulkRestoreResult<StateSpan>> BulkRestoreAsync(
        IEnumerable<Guid> ids, WriteOrigin origin, CancellationToken cancellationToken = default) =>
        RestoreGroupsAsync(
            (db, token) => db.RestoreDeletedGroupAsync<StateSpanEntity>(ids, nameof(StateSpan), token), origin, cancellationToken);

    /// <summary>
    /// Restores the spans <paramref name="restore"/> picks and announces every span it brought back, the other
    /// copies of their groups included, with the live spans whose place in a group, served id or end it changed.
    /// </summary>
    /// <returns>The spans asked for, and the ids left deleted.</returns>
    private async Task<BulkRestoreResult<StateSpan>> RestoreGroupsAsync(
        Func<NocturneDbContext, CancellationToken, Task<GroupRestore<StateSpanEntity>>> restore,
        WriteOrigin origin,
        CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var (answer, change) = await db.ExecuteInTransactionAsync(async token =>
        {
            var group = await restore(db, token);
            List<StateSpanEntity> rows = [.. group.Restored, .. group.Copies];
            var endsHidden = await RestoredEndsHiddenAsync(db, rows, token);
            StateSpan Restored(StateSpanEntity row) => StateSpanSettlement.Answer(row, endsHidden.Contains(row.Id), ownEnd: null);
            var moves = await MovesOfRestoreAsync(db, group, rows, token);
            return (
                new BulkRestoreResult<StateSpan>
                {
                    Restored = [.. group.Restored.Select(row => db.AsAnswered(row, Restored(row)))],
                    Conflicts = group.Conflicts,
                    Hidden = group.Hidden,
                },
                ChangeOf(
                    origin,
                    created: [.. rows.Select(row => new WrittenSpan(row, Restored(row)))],
                    moves: moves,
                    beside: await MovedBesideAsync(db, moves, rows, token),
                    neighbours: await StoredAsync(db, group.Reidentified.Union(group.Settled), token)));
        }, ct: cancellationToken);
        await PublishAsync(change);
        return answer;
    }

    /// <summary>
    /// The copies <paramref name="group"/> hid and showed, with the flags of the restored <paramref name="rows"/> read
    /// again: they were loaded before the restore locked their groups, and another write can relink them until then.
    /// </summary>
    private static async Task<CopyMoves> MovesOfRestoreAsync(
        NocturneDbContext db, GroupRestore<StateSpanEntity> group, IReadOnlyList<StateSpanEntity> rows, CancellationToken ct)
    {
        Guid[] ids = [.. rows.Select(row => row.Id)];
        var flags = await db.StateSpans.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.IsDuplicate })
            .ToListAsync(ct);
        return new CopyMoves(
            [.. group.Demoted, .. flags.Where(s => s.IsDuplicate).Select(s => s.Id)],
            [.. group.Promoted, .. flags.Where(s => !s.IsDuplicate).Select(s => s.Id)],
            Joined: []);
    }

    /// <summary>
    /// The ones of <paramref name="rows"/> a restore answers with no end (<see cref="StateSpanSettlement.Answer(StateSpanEntity)"/>).
    /// </summary>
    /// <remarks>
    /// A clamped member can restore only a span it can read, so one it can no longer read was ended by the
    /// restore and had no end of its own. Its end is answered when the member can read the span that gave it.
    /// One it can still read is answered as stored, even where it names a deleted span: its end is its own.
    /// </remarks>
    private static async Task<IReadOnlySet<Guid>> RestoredEndsHiddenAsync(
        NocturneDbContext db, IReadOnlyList<StateSpanEntity> rows, CancellationToken ct)
    {
        List<StateSpanEntity> ended = db.HistoryClamped ? [.. rows.Where(r => r.SupersededById is not null)] : [];
        if (ended.Count == 0)
            return new HashSet<Guid>();

        Guid[] ids = [.. ended.Select(r => r.Id).Union(ended.Select(r => r.SupersededById!.Value))];
        await db.PlanForEachArrayAsync(ids.Length, ct);
        var readable = await db.StateSpans.Where(s => ids.Contains(s.Id)).Select(s => s.Id).ToHashSetAsync(ct);
        return ended
            .Where(r => !readable.Contains(r.Id) && !readable.Contains(r.SupersededById!.Value))
            .Select(r => r.Id)
            .ToHashSet();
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
            var moved = new HashSet<Guid>();
            var count = await db.StateSpans.PurgeAsync(
                s => s.Source == source, StateSpanSupersessionExtensions.ReleaseCause.Replaced, moved, ct);
            var written = stateSpans.Select(StateSpanMapper.ToEntity).ToList();
            db.StateSpans.AddRange(written);
            await db.SaveChangesAsync(ct);
            moved.UnionWith((await db.SupersedeByArrivedAsync([.. written.Select(s => s.Id)], asGiven: true, ct)).Keys);
            return (
                Purged: count,
                Vanished: (IReadOnlyList<StateSpan>)[.. replaced.Select(StateSpanMapper.ToDomainModel)],
                Created: AsStored(written),
                Neighbours: await StoredAsync(db, moved, ct));
        }, ct: cancellationToken);
        if (purged.Purged > 0 || stateSpans.Count > 0)
            await PublishAsync(ChangeOf(origin, created: purged.Created, deleted: purged.Vanished, neighbours: purged.Neighbours));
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
        CancellationToken cancellationToken = default) =>
        await HistoryReadWindow.BetweenChangesAsync(
            this, (category, "active", state), [at], ChangesOf(category, cancellationToken),
            () => ReadActiveAtAsync(category, state, at, cancellationToken));

    private async Task<StateSpan?> ReadActiveAtAsync(
        StateSpanCategory category, string? state, DateTime at, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if (category == StateSpanCategory.TemporaryTarget)
            return await RunningTargetAtAsync(db, state, at, cancellationToken);

        var categoryString = category.ToString();
        var active = Readable(db)
            .Where(s => s.Category == categoryString && (state == null || s.State == state))
            .ActiveAt(s => s.StartTimestamp, s => s.EndTimestamp, at)
            .WhereCanRunAt(at);
        var entity = await active
            .ExcludeDuplicates()
            .OrderByDescending(s => s.StartTimestamp)
            .FirstOrDefaultAsync(cancellationToken);
        return entity is null ? null : Served(db, entity);
    }

    /// <inheritdoc />
    public async Task<bool> IsOverrunAtAsync(
        StateSpanCategory category,
        string? state,
        DateTime at,
        CancellationToken cancellationToken = default) =>
        StateSpanLongestRun.Of(category) is { } longest
        && await HistoryReadWindow.BetweenChangesAsync(
            this, (category, "overrun", state), [at], ChangesOf(category, cancellationToken),
            () => ReadOverrunAtAsync(category, state, at, longest, cancellationToken));

    private async Task<bool> ReadOverrunAtAsync(
        StateSpanCategory category, string? state, DateTime at, TimeSpan longest, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var categoryString = category.ToString();
        var oldestOpen = at - longest;
        var started = Readable(db)
            .Where(s => s.Category == categoryString && s.StartTimestamp <= at)
            .ExcludeDuplicates();
        return await started
            .Where(s => s.StartTimestamp == started.Max(n => (DateTime?)n.StartTimestamp))
            .AnyAsync(
                s => s.EndTimestamp == null && s.StartTimestamp < oldestOpen && (state == null || s.State == state),
                cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> GetOpenAtAsync(
        StateSpanCategory category,
        DateTime at,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var categoryString = category.ToString();
        var oldestOpen = StateSpanLongestRun.Of(category) is { } longest ? at - longest : DateTime.MinValue.ToUniversalTime();
        var started = Readable(db)
            .Where(s => s.Category == categoryString && s.StartTimestamp <= at)
            .ExcludeDuplicates();
        var open = await started
            .Where(s => s.EndTimestamp == null
                && (s.StartTimestamp >= oldestOpen
                    || s.StartTimestamp == started.Max(n => (DateTime?)n.StartTimestamp)))
            .OrderByDescending(s => s.StartTimestamp)
            .ToListAsync(cancellationToken);
        return [.. open.Select(row => Served(db, row))];
    }

    /// <summary>
    /// The target running at <paramref name="at"/> by <see cref="TemporaryTargetRuns"/>. Only the spans at the
    /// newest start are read: every earlier target was ended there.
    /// </summary>
    private static async Task<StateSpan?> RunningTargetAtAsync(
        NocturneDbContext db, string? state, DateTime at, CancellationToken cancellationToken)
    {
        var started = Readable(db)
            .Where(s => s.Category == nameof(StateSpanCategory.TemporaryTarget) && s.StartTimestamp <= at)
            .ExcludeDuplicates();
        var spans = await NewestFirst(started
                .Where(s => s.StartTimestamp == started.Max(n => (DateTime?)n.StartTimestamp)))
            .ToListAsync(cancellationToken);
        return TemporaryTargetRuns.Of(spans.Select(s => Served(db, s)))
            .Where(run => (run.EndMills is null || run.EndMills > at.ToMills()) && (state is null || run.Span.State == state))
            .Select(run => run.Span)
            .FirstOrDefault();
    }

    /// <inheritdoc />
    public async Task<StateSpan?> GetNewestPumpSuspensionAsync(DateTime to, CancellationToken cancellationToken = default)
    {
        if (!HistoryReadWindow.Holds(to))
            return await ReadNewestPumpSuspensionAsync(to, cancellationToken);

        var heldFrom = HistoryReadWindow.Current!.HeldFrom;
        return (await HeldPumpModesAsync(cancellationToken))
            .FirstOrDefault(s => s.Row.StartTimestamp >= heldFrom && s.Row.StartTimestamp <= to
                && s.Suspension && s.Row.EndTimestamp != s.Row.StartTimestamp)?.Span
            ?? await HistoryReadWindow.HeldAsync(
                this, "newest suspension before the held spans",
                () => ReadNewestPumpSuspensionAsync(heldFrom.AddMicroseconds(-1), cancellationToken));
    }

    private async Task<StateSpan?> ReadNewestPumpSuspensionAsync(DateTime to, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var category = nameof(StateSpanCategory.PumpMode);
        var entity = await NewestFirst(Readable(db)
                .Where(s => s.Category == category && s.StartTimestamp <= to
                    && (s.EndTimestamp == null || s.EndTimestamp != s.StartTimestamp))
                .Where(StateSpanSuccession.OnLine(PumpModeLine.Suspension))
                .ExcludeDuplicates())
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
        var asked = categories.ToList();
        if (asked is [var only] && from is { } start && to is { } end
            && HistoryReadWindow.Holds(start) && HistoryReadWindow.Holds(end))
        {
            return new()
            {
                [only] = only == StateSpanCategory.PumpMode
                    ? [.. InWindow(await HeldPumpModesAsync(cancellationToken), start, end)]
                    : [.. await HistoryReadWindow.BetweenChangesAsync(
                        this, (only, "window"), [start, end], ChangesOf(only, cancellationToken),
                        async () => (await ReadByCategoriesAsync(asked, start, end, cancellationToken))[only])],
            };
        }

        return await ReadByCategoriesAsync(asked, from, to, cancellationToken);
    }

    /// <summary>A pump mode, and whether it is on the suspension line (<see cref="PumpModeLines"/>).</summary>
    private sealed record HeldPumpMode(StateSpanEntity Row, StateSpan Span, bool Suspension);

    private static readonly Func<StateSpanEntity, bool> OnSuspensionLine =
        StateSpanSuccession.OnLine(PumpModeLine.Suspension).Compile();

    /// <summary>
    /// What <see cref="GetByCategories"/> answers for the pump modes of all the time the open
    /// <see cref="HistoryReadWindow"/> holds, newest first. The suspensions are read over a window that moves with each
    /// instant, so they are cut from these (<see cref="InWindow"/>).
    /// </summary>
    private Task<List<HeldPumpMode>> HeldPumpModesAsync(CancellationToken cancellationToken)
    {
        var window = HistoryReadWindow.Current!;
        return HistoryReadWindow.HeldAsync(this, "pump modes", async () =>
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            var rows = await RowsByCategoriesAsync(
                db, [nameof(StateSpanCategory.PumpMode)], window.HeldFrom, window.HeldTo, cancellationToken);
            return rows
                .OrderByDescending(row => row.StartTimestamp).ThenByDescending(row => row.Id)
                .Select(row => new HeldPumpMode(row, Served(db, row), OnSuspensionLine(row)))
                .ToList();
        });
    }

    /// <summary>
    /// The spans of <paramref name="held"/> that <see cref="RowsByCategoriesAsync"/> reads over a window inside theirs.
    /// A span carried in is the newest of its line before the window. One missing from <paramref name="held"/> ended
    /// before all of them began, so it would not have been carried in.
    /// </summary>
    private static IEnumerable<StateSpan> InWindow(List<HeldPumpMode> held, DateTime from, DateTime to)
    {
        from = HistoryReadWindow.Stored(from);
        var carriedIn = held
            .Where(s => s.Row.StartTimestamp < from && s.Row.EndTimestamp != s.Row.StartTimestamp)
            .GroupBy(s => s.Suspension)
            .Select(line => line.First())
            .Where(s => s.Row.EndTimestamp is null)
            .ToHashSet();
        return held
            .Where(s => s.Row.StartTimestamp <= to
                && (carriedIn.Contains(s) || (s.Row.EndTimestamp ?? s.Row.StartTimestamp) >= from))
            .Select(s => s.Span);
    }

    private async Task<Dictionary<StateSpanCategory, List<StateSpan>>> ReadByCategoriesAsync(
        List<StateSpanCategory> categories, DateTime? from, DateTime? to, CancellationToken cancellationToken)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var entities = await RowsByCategoriesAsync(
            db, [.. categories.Select(c => c.ToString())], from, to, cancellationToken);

        var result = categories.ToDictionary(c => c, c => new List<StateSpan>());

        foreach (var span in entities.Select(s => Served(db, s)))
            result[span.Category].Add(span);

        return result;
    }

    private async Task<List<StateSpanEntity>> RowsByCategoriesAsync(
        NocturneDbContext db, List<string> categoryStrings, DateTime? from, DateTime? to, CancellationToken cancellationToken)
    {
        var query = Readable(db)
            .Where(s => categoryStrings.Contains(s.Category))
            .ExcludeDuplicates();

        query = query.InWindow(s => s.StartTimestamp, null, to);

        if (from.HasValue)
        {
            var entities = await query
                .OverlapsWindow(
                    s => s.StartTimestamp, s => s.EndTimestamp, from, null, open: OpenSpanRule.OnlyWhenStartedInWindow)
                .ToListAsync(cancellationToken);

            // A store with never-closed spans can hold any number of open spans from before
            // the window.
            foreach (var category in categoryStrings)
            {
                var before = query.Where(s => s.Category == category && s.StartTimestamp < from.Value).WhereCanRunAt(from.Value);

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
                else if (StateSpanSuccession.ExclusiveCategories.Contains(category)
                    && !StateSpanSuccessionRule.EndsOnlyAtRunning(category))
                {
                    var newest = await NewestFirst(before).FirstOrDefaultAsync(cancellationToken);
                    if (newest is { EndTimestamp: null })
                        entities.Add(newest);

                    // A target keeps its planned end in the store, so it can reach into a window that begins
                    // after a later target or cancel ended it (TemporaryTargetRuns).
                    if (newest is not null && category == nameof(StateSpanCategory.TemporaryTarget))
                        entities.RemoveAll(s => s.Category == category && s.StartTimestamp < newest.StartTimestamp);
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

            return entities.OrderByDescending(s => s.StartTimestamp).ToList();
        }

        return await query
            .OrderByDescending(s => s.StartTimestamp)
            .ToListAsync(cancellationToken);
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

        var query = Activities(Readable(db))
            .InWindow(s => s.StartTimestamp, from, to)
            .ExcludeDuplicates();

        var entities = await query
            .OrderByDescending(s => s.StartTimestamp)
            .Skip(skip)
            .Take(count)
            .ToListAsync(cancellationToken);

        return entities.Select(s => Served(db, s)).ToList();
    }

    /// <inheritdoc />
    public async Task<int> CountActivityStateSpansAsync(
        DateTime? from, DateTime? to, CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        return db.IsShareContext
            ? 0
            : await Activities(Readable(db)).InWindow(s => s.StartTimestamp, from, to).ExcludeDuplicates().CountAsync(cancellationToken);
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
    /// span of the source. The categories are a closed set, so the greatest probe is the answer. A start a person set
    /// says nothing of what the source gave, so those spans are left out.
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
              AND (s.edited_fields IS NULL OR ',' || s.edited_fields || ',' NOT LIKE '%,{{nameof(V4RecordBase.Timestamp)}},%')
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
        var latest = await ctx.Database
            .SqlQueryRaw<DateTime?>(sql, parameters)
            .SingleAsync(cancellationToken);
        if (latest is not null)
            return latest;

        // A person moved every span of the source, which had each at the latest when it was stored.
        var spans = ctx.StateSpans.AsNoTracking().Where(s => s.Source == source && categories.Contains(s.Category));
        return await (activities ? Activities(spans) : spans)
            .Where(PersonEdits.IsMoved<StateSpanEntity>(true))
            .MinAsync(s => (DateTime?)(s.StartTimestamp < s.SysCreatedAt ? s.StartTimestamp : s.SysCreatedAt), cancellationToken);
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

        var entity = await FindByIdAsync(Activities(Readable(db)), id, cancellationToken);

        return entity != null ? Served(db, entity) : null;
    }

    /// <summary>
    /// Create multiple state spans from Activities
    /// </summary>
    /// <param name="stateSpans">The collection of activity state spans to create.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The activity state spans created or updated, with those the writer's history clamp refused.</returns>
    public async Task<BulkWrite<StateSpan>> CreateActivitiesAsStateSpansAsync(
        IEnumerable<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        var spans = stateSpans.ToList();
        var rejected = new List<BulkWriteRejection<StateSpan>>();
        var writes = await StoreRefusal.WriteEachRefusedAloneAsync(
            spans,
            batch => UpsertAsync(batch, origin, keyed: false, activities: true, cancellationToken),
            (span, refusal) =>
            {
                _logger.LogRefused(nameof(StateSpan), refusal.Message, span.Source ?? "api", refusal);
                rejected.Add(new(spans.FindIndex(s => ReferenceEquals(s, span)), span, refusal.Message));
            },
            refuses: ex => ex is HistoryClampRefusalException);
        List<StateSpanUpsert> upserted = [.. writes.SelectMany(w => w)];
        List<StateSpan> Of(Func<UpsertOutcome, bool> outcome) =>
            [.. upserted.Where(w => w.Outcome is { } o && outcome(o)).Select(w => w.Span)];
        return new BulkWrite<StateSpan>(Of(_ => true), upserted.Count(w => w.Outcome is null && !w.HeldByAnotherSource))
        {
            SpansKept =
            [
                .. upserted.Where(w => w.Outcome is not null || w.Kept is not null)
                    .Select((w, position) => (w, position))
                    .Where(at => at.w.Kept is not null)
                    .Select(at => new KeptSpan<StateSpan>(at.position, at.w.Span, at.w.Kept!.Value)),
            ],
            Updated = Of(o => o == UpsertOutcome.Updated),
            Unchanged = Of(o => o == UpsertOutcome.Unchanged),
            Rejected = rejected,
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
        id, stateSpan, Activities, keepRecordId: true, activity: true, writable: null, origin, cancellationToken);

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
        return await AgainAfterAnEditAsync<IReadOnlyList<StateSpan>>(async () =>
        {
            await using var db = await _contexts.CreateAsync(cancellationToken);
            var entity = await FindByIdAsync(
                Activities(db.StateSpans), id, cancellationToken);
            if (entity == null)
                return [];

            try
            {
                return await SoftDeleteWithCopiesAsync(
                    db, entity, origin, cancellationToken,
                    token => LockGroupToDeleteAsync(db, entity.Id, Activities, writable: null, token));
            }
            catch (LeftScopeException)
            {
                return [];
            }
        });
    }

    #endregion
}
