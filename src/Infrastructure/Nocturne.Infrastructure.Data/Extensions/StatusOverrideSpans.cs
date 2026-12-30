using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Finds the <see cref="StateSpanCategory.Override"/> spans that device statuses opened. Such a span has its
/// status's device as its source, not the source of its snapshots, so it is found by the status's own key.
/// </summary>
internal static class StatusOverrideSpans
{
    /// <summary>What one snapshot of a device status says about the override span the status opened.</summary>
    internal sealed record StatusSnapshotRow(Guid Id, string? LegacyId, string? Device, DateTime Timestamp, string? OverrideJson)
    {
        /// <summary>The key the status is addressed by, which a span it opened is stored under.</summary>
        public string Key => LegacyId ?? MongoObjectId.FromGuid(Id);
    }

    /// <summary>The override spans that purged statuses opened.</summary>
    /// <param name="Live">The live ones, which <see cref="IStatusOverrideKeeper"/> decides on.</param>
    /// <param name="Deleted">The row ids of the deleted ones.</param>
    internal sealed record PurgedOverrides(OpenedStatusOverrides Live, Guid[] Deleted)
    {
        internal static readonly PurgedOverrides None = new(new([], []), []);
    }

    /// <summary>A stored override span with the snapshots of the status that opened it.</summary>
    private sealed record OpenedSpan(StateSpanEntity Row, StateSpan Span, string? SentOverrideJson, IReadOnlySet<Guid> SnapshotsAtStart);

    internal static async Task<List<StatusSnapshotRow>> ReadSnapshotRowsAsync(
        IQueryable<ApsSnapshotEntity> aps,
        IQueryable<PumpSnapshotEntity> pumps,
        IQueryable<UploaderSnapshotEntity> uploaders,
        CancellationToken ct) =>
    [
        .. await aps.AsNoTracking()
            .Select(e => new StatusSnapshotRow(e.Id, e.LegacyId, e.Device, e.Timestamp, e.OverrideJson))
            .ToListAsync(ct),
        .. await pumps.AsNoTracking()
            .Select(e => new StatusSnapshotRow(e.Id, e.LegacyId, e.Device, e.Timestamp, null))
            .ToListAsync(ct),
        .. await uploaders.AsNoTracking()
            .Select(e => new StatusSnapshotRow(e.Id, e.LegacyId, e.Device, e.Timestamp, null))
            .ToListAsync(ct),
    ];

    /// <summary>
    /// Whether one of <paramref name="snapshots"/> belongs to the status that opened <paramref name="span"/>: the
    /// span is keyed to it, from its device, starts at its time and is not from a treatment.
    /// </summary>
    internal static bool IsOpenedByOneOf(
        this StateSpan span, IEnumerable<StatusSnapshotRow> snapshots, out string? sentOverrideJson)
    {
        var openers = OpenersOf(span.OriginalId, span.Source, span.StartTimestamp, snapshots).ToList();
        sentOverrideJson = openers.OrderByDescending(r => r.Id).Select(r => r.OverrideJson).FirstOrDefault(json => json is not null);
        return openers.Count > 0 && !span.Metadata.IsFromTreatment();
    }

    private static IEnumerable<StatusSnapshotRow> OpenersOf(
        string? key, string? source, DateTime start, IEnumerable<StatusSnapshotRow> snapshots) =>
        snapshots.Where(r => LegacyIdCase.Stored(r.Key) == LegacyIdCase.Stored(key)
            && StateSpan.StoredSource(r.Device) == source && r.Timestamp == start);

    /// <summary>
    /// The override spans opened by the statuses <paramref name="selector"/> names, deleted statuses included. A
    /// source's do not include the spans it names itself: it is then their device, so every status that could
    /// carry them goes with it.
    /// </summary>
    internal static async Task<PurgedOverrides> OverridesOpenedByAsync(
        this NocturneDbContext db, RecordSelector selector, bool includingDeleted, CancellationToken ct)
    {
        IQueryable<StateSpanEntity> spans = db.StateSpans;
        if (includingDeleted)
            spans = spans.IncludingDeleted();
        if (selector is RecordSelector.BySource)
            spans = spans.Where(SourceFilter.Not(SpansNamedBy(selector)));

        var opened = await OpenedAsync(
            db, spans,
            db.ApsSnapshots.IncludingDeleted().Where(SourceFilter.Named<ApsSnapshotEntity>(selector)),
            db.PumpSnapshots.IncludingDeleted().Where(SourceFilter.Named<PumpSnapshotEntity>(selector)),
            db.UploaderSnapshots.IncludingDeleted().Where(SourceFilter.Named<UploaderSnapshotEntity>(selector)),
            ct);
        if (opened.Count == 0)
            return PurgedOverrides.None;

        var live = opened.Where(o => o.Row.DeletedAt is null).ToList();
        var contested = await ContestedAsync(db, selector, [.. live.Select(o => o.Row.Id)], ct);
        IReadOnlyList<LiveOverride> beside = contested.Count == 0
            ? []
            : await LiveOverridesAsync(db, selector, live.Select(o => o.Row.Id).ToHashSet(), contested, ct);
        return new PurgedOverrides(
            new OpenedStatusOverrides(
                [.. live.Select(o => new OpenedStatusOverride(
                    o.Row.Id, o.Span, o.SentOverrideJson, o.SnapshotsAtStart, contested.Contains(o.Row.Id)))],
                beside),
            [.. opened.Where(o => o.Row.DeletedAt is not null).Select(o => o.Row.Id)]);
    }

    /// <summary>
    /// Every live override span. One leaves when it is <paramref name="opened"/> and not
    /// <paramref name="contested"/>, or when <paramref name="selector"/> names it itself, as a treatment's of the
    /// purged source, and no other writer's status holds it (<see cref="OverridesHeldByOthersAsync"/>).
    /// </summary>
    private static async Task<IReadOnlyList<LiveOverride>> LiveOverridesAsync(
        NocturneDbContext db, RecordSelector selector, IReadOnlySet<Guid> opened, IReadOnlySet<Guid> contested,
        CancellationToken ct)
    {
        const string category = nameof(StateSpanCategory.Override);
        var overrides = db.StateSpans.AsNoTracking().Where(s => s.Category == category);
        var rows = await overrides
            .Select(s => new { s.Id, s.LegacyId, s.StartTimestamp, s.EndTimestamp, s.IsDuplicate })
            .ToListAsync(ct);
        var leaving = await overrides.Where(SpansNamedBy(selector)).Select(s => s.Id).ToHashSetAsync(ct);
        leaving.ExceptWith(await db.OverridesHeldByOthersAsync(selector, ct));
        leaving.UnionWith(opened);
        leaving.ExceptWith(contested);

        var groups = (await DuplicateGroupPrimaries.GroupLinksAsync(
                db, RecordType.StateSpan, [.. rows.Where(r => r.IsDuplicate).Select(r => r.Id)], ct))
            .DistinctBy(l => l.RecordId)
            .ToDictionary(l => l.RecordId, l => l.CanonicalId);
        return
        [
            .. rows.Select(r => new LiveOverride(
                r.LegacyId ?? r.Id.ToString(), r.StartTimestamp, r.EndTimestamp,
                groups.TryGetValue(r.Id, out var group) ? group : null, r.IsDuplicate, leaving.Contains(r.Id))),
        ];
    }

    /// <summary>
    /// The live override spans <paramref name="selector"/> names that a live status it does not name holds. A span
    /// keeps the writer of the status that first opened it, so a purge of that writer names a span that another
    /// writer's status now carries.
    /// </summary>
    internal static async Task<Guid[]> OverridesHeldByOthersAsync(
        this NocturneDbContext db, RecordSelector selector, CancellationToken ct)
    {
        if (selector is RecordSelector.BySource)
            return [];

        var held = await OpenedAsync(
            db, db.StateSpans.Where(SpansNamedBy(selector)),
            db.ApsSnapshots.Where(SourceFilter.NotNamed<ApsSnapshotEntity>(selector)),
            db.PumpSnapshots.Where(SourceFilter.NotNamed<PumpSnapshotEntity>(selector)),
            db.UploaderSnapshots.Where(SourceFilter.NotNamed<UploaderSnapshotEntity>(selector)),
            ct);
        return [.. held.Select(o => o.Row.Id)];
    }

    internal static Expression<Func<StateSpanEntity, bool>> SpansNamedBy(RecordSelector selector) =>
        SourceFilter.For<StateSpanEntity>(selector, V4RecordTables.SpansFrom);

    /// <summary>The override spans of <paramref name="spans"/> that a status of the snapshots given opened.</summary>
    /// <remarks>
    /// A source can hold hundreds of thousands of statuses and a tenant holds few override spans, so the statuses
    /// are read at the spans' start times only, and a span is read whole only once its status is found.
    /// </remarks>
    private static async Task<List<OpenedSpan>> OpenedAsync(
        NocturneDbContext db,
        IQueryable<StateSpanEntity> spans,
        IQueryable<ApsSnapshotEntity> aps,
        IQueryable<PumpSnapshotEntity> pumps,
        IQueryable<UploaderSnapshotEntity> uploaders,
        CancellationToken ct)
    {
        const string category = nameof(StateSpanCategory.Override);
        var keyed = await spans.AsNoTracking()
            .Where(s => s.Category == category && s.LegacyId != null)
            .Select(s => new { s.Id, s.LegacyId, s.Source, s.StartTimestamp })
            .ToListAsync(ct);
        if (keyed.Count == 0)
            return [];

        DateTime[] starts = [.. keyed.Select(s => s.StartTimestamp).Distinct()];
        return await db.ReadPlannedForAsync<List<OpenedSpan>>(keyed.Count, async token =>
        {
            var snapshots = (await ReadSnapshotRowsAsync(
                    aps.Where(e => starts.Contains(e.Timestamp)),
                    pumps.Where(e => starts.Contains(e.Timestamp)),
                    uploaders.Where(e => starts.Contains(e.Timestamp)),
                    token))
                .ToLookup(r => r.Timestamp);
            Guid[] ids =
            [
                .. keyed.Where(s => OpenersOf(s.LegacyId, s.Source, s.StartTimestamp, snapshots[s.StartTimestamp]).Any())
                    .Select(s => s.Id),
            ];
            if (ids.Length == 0)
                return [];

            var opened = new List<OpenedSpan>();
            foreach (var row in await spans.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(token))
            {
                var span = StateSpanMapper.ToDomainModel(row);
                var atStart = snapshots[row.StartTimestamp];
                if (span.IsOpenedByOneOf(atStart, out var sent))
                    opened.Add(new OpenedSpan(
                        row, span, sent, atStart.Where(r => StateSpan.StoredSource(r.Device) == row.Source).Select(r => r.Id).ToHashSet()));
            }

            return opened;
        }, ct);
    }

    private static IQueryable<TEntity> NarrowByDataSources<TEntity>(
        IQueryable<TEntity> query, IReadOnlyList<string?> sources)
        where TEntity : class, ISourcedEntity
    {
        var hasNull = sources.Any(s => s is null);
        string[] nonNull = [.. sources.OfType<string>()];
        if (hasNull && nonNull.Length > 0)
            return query.Where(e => e.DataSource == null || nonNull.Contains(e.DataSource));
        if (hasNull)
            return query.Where(e => e.DataSource == null);
        return query.Where(e => e.DataSource != null && nonNull.Contains(e.DataSource));
    }

    /// <summary>
    /// The live spans of <paramref name="ids"/> that are <see cref="OpenedStatusOverride.Contested"/>: a status can
    /// carry a span from its start, or from a later time before its end.
    /// </summary>
    /// <remarks>
    /// A device whose name only starts with the span's source counts too, since the source can be a cut name
    /// (<see cref="StateSpan.StoredSource"/>). The keeper compares exactly.
    /// </remarks>
    private static async Task<HashSet<Guid>> ContestedAsync(
        NocturneDbContext db, RecordSelector selector, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];

        var apsBase = db.ApsSnapshots.Where(SourceFilter.NotNamed<ApsSnapshotEntity>(selector));
        var pumpsBase = db.PumpSnapshots.Where(SourceFilter.NotNamed<PumpSnapshotEntity>(selector));
        var uploadersBase = db.UploaderSnapshots.Where(SourceFilter.NotNamed<UploaderSnapshotEntity>(selector));

        // Negated DataSource filters force (tenant_id, timestamp) scans over excluded sources.
        // Resolve the distinct remaining sources first so single-source tenants exit early and
        // multi-source queries stay bounded on (tenant_id, data_source, timestamp).
        var apsSources = await apsBase.Select(a => a.DataSource).Distinct().ToListAsync(ct);
        var pumpSources = await pumpsBase.Select(p => p.DataSource).Distinct().ToListAsync(ct);
        var uploaderSources = await uploadersBase.Select(u => u.DataSource).Distinct().ToListAsync(ct);
        if (apsSources.Count == 0 && pumpSources.Count == 0 && uploaderSources.Count == 0)
            return [];

        // An open span needs an upper bound too, or the scan for each one has no end condition.
        var never = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var longestList = Math.Max(ids.Length, Math.Max(apsSources.Count, Math.Max(pumpSources.Count, uploaderSources.Count)));

        return await db.ReadPlannedForAsync(longestList, async token =>
        {
            var contested = new HashSet<Guid>();

            if (apsSources.Count > 0)
            {
                var aps = NarrowByDataSources(apsBase, apsSources);
                contested.UnionWith(await db.StateSpans
                    .Where(s => ids.Contains(s.Id))
                    .Where(s => aps.Any(a => (a.Device == s.Source || a.Device!.StartsWith(s.Source!)) && a.Timestamp == s.StartTimestamp)
                        || aps.Any(a => (a.Device == s.Source || a.Device!.StartsWith(s.Source!))
                            && a.Timestamp > s.StartTimestamp && a.Timestamp < (s.EndTimestamp ?? never)))
                    .Select(s => s.Id)
                    .ToListAsync(token));
            }

            if (pumpSources.Count > 0)
            {
                var pumps = NarrowByDataSources(pumpsBase, pumpSources);
                contested.UnionWith(await db.StateSpans
                    .Where(s => ids.Contains(s.Id))
                    .Where(s => pumps.Any(p => (p.Device == s.Source || p.Device!.StartsWith(s.Source!)) && p.Timestamp == s.StartTimestamp))
                    .Select(s => s.Id)
                    .ToListAsync(token));
            }

            if (uploaderSources.Count > 0)
            {
                var uploaders = NarrowByDataSources(uploadersBase, uploaderSources);
                contested.UnionWith(await db.StateSpans
                    .Where(s => ids.Contains(s.Id))
                    .Where(s => uploaders.Any(u => (u.Device == s.Source || u.Device!.StartsWith(s.Source!)) && u.Timestamp == s.StartTimestamp))
                    .Select(s => s.Id)
                    .ToListAsync(token));
            }

            return contested;
        }, ct);
    }
}
