using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="ISourceOwnedDataReader"/> and <see cref="ISourceOwnedDataPurge"/> over
/// <see cref="NocturneDbContext"/>, one context of the scope's reader per call.
/// </summary>
/// <remarks>
/// Registered scoped: one instance backs both interfaces. The purge (<see cref="PurgedTables"/>) routes
/// every table of <see cref="V4RecordTables"/> but the glucose ones through the strongest audited path
/// its entity supports, each table in its own transaction. The glucose tables are deleted by their V4
/// repositories; only their re-import release runs here. Entity interfaces decide the path:
/// <list type="bullet">
/// <item>An auditable, soft-deletable record takes the audited soft-delete path, which stamps the
///   <c>deleted_by_user</c> flag the soft-delete dedup reads to block re-import
///   (<see cref="SoftDeleteDedupExtensions"/>).</item>
/// <item>A soft-deletable record that is not auditable (the activity tables, the system events) takes the same path,
///   which soft-deletes and stamps it and records the bulk summary. Its create path reads the stamp on
///   a row holding the record's sync key, primary key or original id, so it blocks re-import the same way; once
///   released, a record keyed by its primary key or original id revives its row in place.</item>
/// </list>
/// A device status's extras row follows its status (<see cref="V4RecordTables.StatusExtrasLeftBy"/>) after the device
/// status tables, uncounted and unannounced, since no alert or cache reads its writes; a release revives no row. A
/// status that is its extras row alone (<see cref="V4RecordTables.StatusesWithoutSnapshot"/>) is counted, deleted and
/// released by the row's own source or writer, unannounced too.
/// An override span a device status opened has the status's device as its source, so it follows its status too
/// (<see cref="StatusOverrideSpans"/>), counted with the state spans, unless a status that stays still
/// carries it (<see cref="IStatusOverrideKeeper"/>). The spans are settled before any table is purged, so a purge
/// that stops partway leaves the statuses that name the rest of them. A release frees its tombstone with the status's.
/// Each purge and each release announces once, after its tables have committed, which model types it
/// changed (<see cref="IRecordChangePublisher"/>), so the legacy read caches stop serving them and the
/// alert rules over them are evaluated. A purge then announces the spans it opened again (<see cref="ReopenedSpans"/>).
/// </remarks>
public class SourceOwnedDataRepository : ISourceOwnedDataReader, ISourceOwnedDataPurge
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly IAuditContext _audit;
    private readonly IStatusOverrideKeeper _overrides;
    private readonly IRecordChangePublisher? _changes;
    private readonly ILogger<SourceOwnedDataRepository>? _logger;

    /// <summary>
    /// A module whose calls each open their own context and attribute writes to <paramref name="audit"/>.
    /// The actor is required: a purge with no actor reads as a system mutation, which stamps no
    /// <c>deleted_by_user</c> flag, so the next sync would re-import what the user deleted.
    /// </summary>
    public SourceOwnedDataRepository(
        INocturneDbContextFactory contexts, IAuditContext audit, IStatusOverrideKeeper overrides,
        IRecordChangePublisher? changes = null, ILogger<SourceOwnedDataRepository>? logger = null)
    {
        _logger = logger;
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _overrides = overrides ?? throw new ArgumentNullException(nameof(overrides));
        _changes = changes;
    }

    private Task ReportWrittenAsync(IReadOnlyCollection<Type> models) =>
        models.Count == 0
            ? Task.CompletedTask
            : _changes.PublishWrittenAsync(models);

    /// <summary>The tables a purge deletes from (<see cref="SourceOwnedDataRepository"/>).</summary>
    private static readonly IReadOnlyList<V4RecordTable> PurgedTables =
        [.. V4RecordTables.All.Where(t => t.Kind != V4RecordKind.Glucose)];

    /// <summary>The tables a source's stats report the oldest time of too.</summary>
    private static readonly Type[] ExtentTables = [typeof(SensorGlucoseEntity), typeof(StateSpanEntity)];

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<GlucoseDeviceStats>> GlucoseDevicesAsync(
        DateTime windowStart, DateTime last24Hours, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var devices = await db
            .SensorGlucose.Where(e => e.Timestamp >= windowStart && e.Device != null && e.Device != "")
            .GroupBy(e => e.Device)
            .Select(g => new
            {
                Device = g.Key!,
                DataSource = g.Max(e => e.DataSource),
                LastTimestamp = g.Max(e => e.Timestamp),
                FirstTimestamp = g.Min(e => e.Timestamp),
                TotalCount = g.LongCount(),
                Last24HCount = g.Count(e => e.Timestamp >= last24Hours),
            })
            .OrderBy(d => d.Device)
            .ToListAsync(ct);

        return devices
            .Select(d => new GlucoseDeviceStats(
                d.Device, d.DataSource, d.TotalCount, d.Last24HCount, d.LastTimestamp, d.FirstTimestamp))
            .ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<DeviceTokenLabel>> GlucoseTokenLabelsAsync(
        IReadOnlyCollection<string> devices, DateTime windowStart, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var labels = await db.SensorGlucose
            .Where(e => e.Timestamp >= windowStart && e.Device != null && devices.Contains(e.Device))
            .Join(
                db.OAuthGrants.Where(g => g.GrantType == OAuthGrantTypes.Direct && g.Label != null),
                e => e.WriterGrantId, g => g.Id, (e, g) => new { e.Device, g.Label, e.Timestamp })
            .GroupBy(e => new { e.Device, e.Label })
            .Select(g => new { g.Key.Device, g.Key.Label, Latest = g.Max(e => e.Timestamp) })
            .ToListAsync(ct);

        return labels
            .GroupBy(l => l.Device!)
            .Select(g => new DeviceTokenLabel(g.Key, g.MaxBy(l => l.Latest)!.Label!))
            .ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<ApsDeviceLastSeen>> ApsSnapshotDevicesAsync(
        DateTime windowStart, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var devices = await db
            .ApsSnapshots.Where(ds => ds.Timestamp >= windowStart && ds.Device != null && ds.Device != "")
            .GroupBy(ds => ds.Device)
            .Select(g => new
            {
                Device = g.Key!,
                DataSource = g.Max(ds => ds.DataSource),
                Latest = g.Max(ds => ds.Timestamp),
                AidAlgorithm = g.OrderByDescending(ds => ds.Timestamp).Select(ds => ds.AidAlgorithm).FirstOrDefault(),
            })
            .ToListAsync(ct);

        return devices.Select(d => new ApsDeviceLastSeen(d.Device, d.DataSource, d.Latest, d.AidAlgorithm)).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<SourceBucket>> BucketsAsync(
        DateTime windowStart, DateTime last24Hours, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        var buckets = new List<SourceBucket>();
        foreach (var table in V4RecordTables.Attributed)
            buckets.AddRange(await table.BucketsAsync(db, windowStart, last24Hours, ct));
        return buckets;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<WriterBucket>> WriterBucketsAsync(
        DateTime windowStart, DateTime last24Hours, bool shownOnly, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        var buckets = new List<WriterBucket>();
        foreach (var table in V4RecordTables.Attributed)
            buckets.AddRange(await table.WriterBucketsAsync(db, windowStart, last24Hours, shownOnly, ct));
        return buckets;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<ArrivedRecords>> LatestArrivalsAsync(
        RecordOrigin origin, ReadableRecords readable, DateTime arrivedSince, int limit, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        var arrivals = new List<ArrivedRecords>();
        foreach (var table in V4RecordTables.Arrivals.Where(t => readable.Models.Contains(t.Model)))
        {
            var records = await table.LatestArrivalsAsync(db, origin, readable, arrivedSince, limit, ct);
            if (records.Count > 0)
                arrivals.Add(new ArrivedRecords(table.Model, records));
        }

        return arrivals;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlySet<string>> SourcesSinceAsync(DateTime since, CancellationToken ct)
    {
        var sources = (await WriterBucketsAsync(since, since, shownOnly: false, ct))
            .SelectMany(bucket => new[] { bucket.DataSource, bucket.Device })
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

        await using var db = await _contexts.CreateAsync(ct);
        var from = new DateTimeOffset(DateTime.SpecifyKind(since, DateTimeKind.Utc));
        sources.UnionWith(await db.ConnectorFoodEntries.AsNoTracking()
            .Where(e => e.ConsumedAt >= from && e.Status != ConnectorFoodEntryStatus.Deleted)
            .Select(e => e.ConnectorSource)
            .Distinct()
            .ToListAsync(ct));
        return sources;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> HoldsRowsByDataSourceAsync(string dataSource, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        foreach (var table in V4RecordTables.Attributed)
        {
            if (await table.HoldsDataSourceAsync(db, dataSource, ct))
                return true;
        }

        return false;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> HoldsRowsAsync(string source, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        foreach (var table in V4RecordTables.Attributed)
        {
            if (await table.HoldsOwnedRowAsync(db, source, ct))
                return true;
        }

        return false;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyDictionary<string, long>> CountsBySourceAsync(
        string source, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var counts = new Dictionary<string, long>();
        void Add(string type, long count)
        {
            if (count > 0) counts[type] = counts.GetValueOrDefault(type) + count;
        }

        var selector = RecordSelector.ForSource(source);
        var opened = await db.OverridesOpenedByAsync(selector, includingDeleted: false, ct);
        long openedOverrides = opened.Live.Spans.Count == 0 ? 0 : await _overrides.CountUnheldAsync(opened.Live, selector, ct);

        // Only now: the keeper reads on contexts of its own.
        await db.HoldConnectionOpenAsync(ct);
        var records = await V4RecordTables.CountRecordsAsync(db, V4RecordTables.Attributed, selector, ct);
        foreach (var table in V4RecordTables.Attributed.Where(V4RecordTables.IsTallied))
        {
            if (table.RecordKeys is null)
                Add(table.DataType, await table.CountAsync(db, source, ct));
            else if (records.Remove(table.DataType, out var count))
                Add(table.DataType, count);
            if (table.Entity == typeof(StateSpanEntity))
                Add(table.DataType, openedOverrides);
        }

        return counts;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<SourceTypeStats>> StatsBySourceAsync(
        string source, DateTime last24Hours, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        var stats = new OrderedDictionary<string, SourceTypeStats>();
        void Add(SourceTypeStats more) =>
            stats[more.DataType] = stats.TryGetValue(more.DataType, out var held) ? held.Plus(more) : more;

        var selector = RecordSelector.ForSource(source);
        foreach (var table in V4RecordTables.Attributed.Where(V4RecordTables.IsTallied))
        {
            if (ExtentTables.Contains(table.Entity) && table.Timed is { } timed)
            {
                Add(await timed.ExtentAsync(db, source, last24Hours, ct));
                continue;
            }

            if (table.RecordKeys is not null)
            {
                Add(new SourceTypeStats(table.DataType, 0, 0, await table.LatestAsync(db, source, ct)));
                continue;
            }

            var total = await table.CountAsync(db, source, ct);
            var recent = total > 0 ? await table.CountAsync(db, source, ct, last24Hours) : 0;
            var latest = total > 0 ? await table.LatestAsync(db, source, ct) : null;
            Add(new SourceTypeStats(table.DataType, total, (int)recent, latest));
        }

        foreach (var (type, total) in await V4RecordTables.CountRecordsAsync(db, V4RecordTables.Attributed, selector, ct))
        {
            if (total == 0)
                continue;

            var recent = await V4RecordTables.CountRecordsAsync(
                db, V4RecordTables.Attributed.Where(t => t.DataType == type), selector, ct, last24Hours);
            stats[type] = stats[type] with { Count = total, CountLast24Hours = (int)recent[type] };
        }

        // Not the keeper's count: it reads per span, and the dashboard asks for the stats too.
        var opened = (await db.OverridesOpenedByAsync(selector, includingDeleted: false, ct)).Live.Spans;
        if (opened.Count > 0)
            Add(new SourceTypeStats(
                SourceDataTypes.StateSpans, opened.Count, opened.Count(o => o.Span.StartTimestamp >= last24Hours),
                opened.Max(o => o.Span.StartTimestamp), opened.Min(o => o.Span.StartTimestamp)));

        Add(await FoodStatsAsync(db, source, last24Hours, ct));
        return [.. stats.Values];
    }

    /// <summary>
    /// The source's food log entries. A diary holds meals planned for later, which are in the total alone: one is
    /// neither from the last 24 hours nor the latest record.
    /// </summary>
    private static async Task<SourceTypeStats> FoodStatsAsync(
        NocturneDbContext db, string source, DateTime last24Hours, CancellationToken ct)
    {
        var from = new DateTimeOffset(DateTime.SpecifyKind(last24Hours, DateTimeKind.Utc));
        var now = from.AddHours(24);
        var food = await db.ConnectorFoodEntries.AsNoTracking()
            .Where(e => e.ConnectorSource == source && e.Status != ConnectorFoodEntryStatus.Deleted)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.LongCount(),
                Last24Hours = g.Count(e => e.ConsumedAt >= from && e.ConsumedAt <= now),
                Latest = g.Max(e => e.ConsumedAt <= now ? (DateTimeOffset?)e.ConsumedAt : null),
                Oldest = g.Min(e => (DateTimeOffset?)e.ConsumedAt),
            })
            .FirstOrDefaultAsync(ct);
        return new SourceTypeStats(
            SourceDataTypes.Food, food?.Count ?? 0, food?.Last24Hours ?? 0,
            food?.Latest?.UtcDateTime, food?.Oldest?.UtcDateTime);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlySet<string>> SourcesWithStatsAsync(
        IReadOnlyCollection<string> sources, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        string[] asked = [.. sources];
        // Ordered for the reason V4RecordTable.HoldsOwnedRow gives.
        Expression<Func<AskedSource, bool>> holdsFood = s => db.ConnectorFoodEntries
            .Where(e => e.ConnectorSource == s.Name && e.Status != ConnectorFoodEntryStatus.Deleted)
            .OrderBy(e => e.ExternalEntryId)
            .Select(e => e.ExternalEntryId)
            .FirstOrDefault() != null;
        var candidate = holdsFood.Parameters[0];
        var name = Expression.Property(candidate, nameof(AskedSource.Name));
        var holdsAny = V4RecordTables.Attributed.Where(V4RecordTables.IsTallied)
            .SelectMany(table => table.HoldsOwnedRow(db, name))
            .Append(holdsFood.Body)
            .Aggregate(Expression.OrElse);

        return await db.Database
            .SqlQuery<AskedSource>($"SELECT unnest({asked}) AS \"Name\"")
            .Where(Expression.Lambda<Func<AskedSource, bool>>(holdsAny, candidate))
            .Select(s => s.Name)
            .ToHashSetAsync(StringComparer.Ordinal, ct);
    }

    private sealed class AskedSource
    {
        public required string Name { get; init; }
    }

    /// <inheritdoc/>
    public virtual IReadOnlyList<string> TreatmentDataTypes { get; } = [.. V4RecordTables.Treatments.Select(t => t.Table.DataType)];

    /// <inheritdoc/>
    public virtual Task<DateTime?> LatestTreatmentTimestampAsync(string source, CancellationToken ct) =>
        TreatmentTimestampAsync(source, latest: true, ct);

    /// <inheritdoc/>
    public virtual Task<DateTime?> OldestTreatmentTimestampAsync(string source, CancellationToken ct) =>
        TreatmentTimestampAsync(source, latest: false, ct);

    private async Task<DateTime?> TreatmentTimestampAsync(string source, bool latest, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        var timestamps = new List<DateTime>();
        foreach (var table in V4RecordTables.Treatments)
        {
            if (await table.EdgeAsync(db, source, latest, ct) is { } edge)
                timestamps.Add(edge);
        }

        return timestamps.Count == 0 ? null : latest ? timestamps.Max() : timestamps.Min();
    }

    /// <inheritdoc/>
    public virtual async Task<PersonChanges> PersonChangesAsync(RecordSelector selector, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        long edited = 0, deleted = 0;
        foreach (var table in TablesOf(selector))
        {
            edited += await table.CountEditedAsync(db, selector, ct);
            deleted += await table.CountDeletedByPersonAsync(db, selector, ct);
        }

        return new PersonChanges(edited, deleted);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<object>> WrittenBackAsync(
        RecordSelector selector, DateTime since, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        var written = new List<object>();
        foreach (var table in TablesOf(selector))
            written.AddRange(await table.WrittenBackAsync(db, selector, since, ct));
        return written;
    }

    /// <inheritdoc/>
    public virtual async Task<int> MealsWithOtherFoodAsync(string source, SourcePart part, bool withDeleted, CancellationToken ct)
    {
        if (!part.Kinds.ContainsKey(typeof(CarbIntake)))
            return 0;

        await using var db = await _contexts.CreateAsync(ct);
        var meals = V4RecordTables.All.OfType<V4RecordTable<CarbIntakeEntity>>().Single().Selected(db, RecordSelector.ForSource(source, part));
        if (withDeleted)
            meals = meals.IncludingDeleted()
                .Where(meal => meal.DeletedAt == null || !EF.Property<bool>(meal, NocturneDbContext.DeletedByUserProperty));
        var readAgain = part.Kinds.ContainsKey(typeof(ConnectorFoodEntry))
            ? (await db.EntryLinesAsync(db.ConnectorFoodEntries.Where(entry => entry.ConnectorSource == source), ct))
                .Select(food => food.LineId).ToList()
            : [];
        return await db.ReadPlannedForAsync(
            readAgain.Count,
            token => meals.CountAsync(
                meal => db.TreatmentFoods.Any(line => line.CarbIntakeId == meal.Id && !readAgain.Contains(line.Id)), token),
            ct);
    }

    private static IEnumerable<V4RecordTable> TablesOf(RecordSelector selector) =>
        V4RecordTables.All.Where(table => V4RecordTables.IsTallied(table)
            && (selector is not RecordSelector.BySource { Part: { } part } || part.Kinds.ContainsKey(table.Model)));

    /// <inheritdoc/>
    public virtual async Task<bool> HoldsAsync(RecordSelector selector, Type model, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return await V4RecordTables.All.Single(t => t.Model == model).HoldsAsync(db, selector, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlySet<DateTime>> DaysOfIdsAsync(
        string source, Type model, string idPrefix, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        return (await V4RecordTables.All.Single(t => t.Model == model).DaysOfIdsAsync(db, source, idPrefix, ct)).ToHashSet();
    }

    /// <inheritdoc/>
    public virtual async Task<ILookup<Type, Guid>> CurrentTreatmentRowsAsync(
        RecordSelector selector, DateTime since, DateTime now, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        await db.HoldConnectionOpenAsync(ct);
        var rows = new List<(Type Model, Guid Id)>();
        foreach (var table in PurgedTables.Where(t => LoopRecords.Entities.Contains(t.Entity)))
            rows.AddRange((await table.CurrentAsync(db, selector, since, now, ct)).Select(id => (table.Model, id)));
        return rows.ToLookup(row => row.Model, row => row.Id);
    }

    /// <inheritdoc/>
    public virtual async Task<SourcePurgeResult> SoftDeleteAsync(RecordSelector selector, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var deleted = new Dictionary<string, long>();
        var written = new HashSet<Type>();
        var reopened = new HashSet<Guid>();
        try
        {
            var opened = await db.OverridesOpenedByAsync(selector, includingDeleted: false, ct);
            var records = await V4RecordTables.CountRecordsAsync(db, PurgedTables, selector, ct);
            var overrides = 0;
            if (opened.Live.Spans.Count > 0)
            {
                written.Add(typeof(StateSpan));
                Guid[] unheld = [.. await _overrides.KeepHeldAsync(opened.Live, selector, ct)];
                overrides = await DeleteSpansAsync(db, db.StateSpans.Where(s => unheld.Contains(s.Id)), unheld.Length, selector.Scope, reopened, ct);
            }

            // First, since a deleted snapshot leaves the extras of its status looking like one that never had any.
            var alone = await V4RecordTables.StatusesWithoutSnapshot.SoftDeleteAsync(db, selector, _audit, reopened, ct);

            var held = await db.OverridesHeldByOthersAsync(selector, ct);
            foreach (var table in PurgedTables)
            {
                var count = held.Length > 0 && table.Entity == typeof(StateSpanEntity)
                    ? await DeleteSpansAsync(
                        db, db.StateSpans.Where(StatusOverrideSpans.SpansNamedBy(selector)).Where(s => !held.Contains(s.Id)),
                        held.Length, selector.Scope, reopened, ct)
                    : await table.SoftDeleteAsync(db, selector, _audit, reopened, ct);
                if (count <= 0) continue;

                if (V4RecordTables.IsTallied(table))
                {
                    deleted[table.DataType] = table.RecordKeys is null
                        ? deleted.GetValueOrDefault(table.DataType) + count
                        : records[table.DataType];
                }

                written.Add(table.Model);
            }

            await db.AuditedSoftDeleteAsync(V4RecordTables.StatusExtrasLeftBy(db, selector), _audit, selector.Scope, ct: ct);

            if (alone > 0)
                deleted[SourceDataTypes.DeviceStatus] = deleted.GetValueOrDefault(SourceDataTypes.DeviceStatus) + alone;
            if (overrides > 0)
                deleted[SourceDataTypes.StateSpans] = deleted.GetValueOrDefault(SourceDataTypes.StateSpans) + overrides;
        }
        finally
        {
            await ReportWrittenAsync(written);
            await ReopenedSpans.AnnounceAsync(db, reopened, _changes, _logger);
        }

        return new SourcePurgeResult(deleted);
    }

    /// <summary>
    /// Soft-deletes <paramref name="spans"/>, which filter by <paramref name="ids"/> row ids. Another source's copy
    /// of such a span is not deleted with it.
    /// </summary>
    private async Task<int> DeleteSpansAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> spans, int ids, string scope, ISet<Guid> reopened, CancellationToken ct)
    {
        if (ids == 0)
            return 0;

        var (count, kept) = await db.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await db.PlanForEachArrayAsync(ids, token);
                return await V4RecordTable<StateSpanEntity>.DeleteMarkingAsync(db, spans, _audit, scope, reopened, token);
            },
            standsWithoutCheck: _ => false,
            ct: ct);
        await LoopRecords.WithholdCopiesAsync<StateSpanEntity>(db, kept, CancellationToken.None);
        return count;
    }

    /// <inheritdoc/>
    public virtual async Task AllowReimportAsync(RecordSelector selector, CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        var written = new HashSet<Type>();
        try
        {
            foreach (var table in V4RecordTables.All)
            {
                if (await table.AllowReimportAsync(db, selector, _audit, ct) > 0)
                    written.Add(table.Model);
            }

            await db.AuditedAllowReimportAsync(V4RecordTables.StatusExtrasLeftBy(db, selector), _audit, selector.Scope, ct);
            await V4RecordTables.StatusesWithoutSnapshot.AllowReimportAsync(db, selector, _audit, ct);

            // The food catalog is no V4 record table, and a purge leaves its foods, but a connector's write
            // leaves out the ones a person deleted.
            if (selector is RecordSelector.BySource { Source: var source, Part: null })
            {
                if (await db.AuditedAllowReimportAsync(db.Foods.Where(f => f.ExternalSource == source), _audit, selector.Scope, ct) > 0)
                    written.Add(typeof(Food));
                await db.ReleaseAsync<FoodEntity>(selector, ct);
            }

            var overrides = (await db.OverridesOpenedByAsync(selector, includingDeleted: true, ct)).Deleted;
            if (overrides.Length > 0 && await ReleaseOverridesAsync(overrides) > 0)
                written.Add(typeof(StateSpan));
        }
        finally
        {
            await ReportWrittenAsync(written);
        }

        Task<int> ReleaseOverridesAsync(Guid[] ids) => db.ExecuteInTransactionAsync(async token =>
        {
            await db.PlanForEachArrayAsync(ids.Length, token);
            return await db.AuditedAllowReimportAsync(
                db.StateSpans.Where(s => ids.Contains(s.Id)), _audit, selector.Scope, token);
        }, ct: ct);
    }
}
