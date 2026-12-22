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

    /// <summary>A span that a purged status opened.</summary>
    /// <param name="Contested">
    /// Whether a live status the purge leaves is stored for the span's device within the span. Only such a status
    /// can carry the span on, and <see cref="IStatusOverrideKeeper"/> decides whether it does.
    /// </param>
    internal sealed record PurgedOverride(OpenedStatusOverride Opened, bool IsDeleted, bool Contested);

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
        var openers = snapshots
            .Where(r => LegacyIdCase.Stored(r.Key) == LegacyIdCase.Stored(span.OriginalId)
                && r.Device == span.Source && r.Timestamp == span.StartTimestamp)
            .ToList();
        sentOverrideJson = openers.OrderByDescending(r => r.Id).Select(r => r.OverrideJson).FirstOrDefault(json => json is not null);
        return openers.Count > 0 && !span.Metadata.IsFromTreatment();
    }

    /// <summary>
    /// The override spans opened by the statuses <paramref name="selector"/> names, deleted statuses included, but
    /// not the spans it names itself.
    /// </summary>
    /// <remarks>
    /// A source can hold hundreds of thousands of statuses and a tenant holds few override spans, so the statuses
    /// are read at the spans' start times only.
    /// </remarks>
    internal static async Task<IReadOnlyList<PurgedOverride>> OverridesOpenedByAsync(
        this NocturneDbContext db, RecordSelector selector, bool includingDeleted, CancellationToken ct)
    {
        const string category = nameof(StateSpanCategory.Override);
        IQueryable<StateSpanEntity> stored = db.StateSpans;
        if (includingDeleted)
            stored = stored.IncludingDeleted();
        var spans = await stored.AsNoTracking()
            .Where(s => s.Category == category && s.LegacyId != null)
            .Where(Not(SourceFilter.For<StateSpanEntity>(selector, source => s => s.Source == source)))
            .ToListAsync(ct);
        if (spans.Count == 0)
            return [];

        DateTime[] starts = [.. spans.Select(s => s.StartTimestamp).Distinct()];
        return await db.ReadPlannedForAsync<IReadOnlyList<PurgedOverride>>(Math.Max(starts.Length, spans.Count), async token =>
        {
            var snapshots = (await ReadSnapshotRowsAsync(
                    db.ApsSnapshots.IncludingDeleted().Where(Named<ApsSnapshotEntity>(selector)).Where(e => starts.Contains(e.Timestamp)),
                    db.PumpSnapshots.IncludingDeleted().Where(Named<PumpSnapshotEntity>(selector)).Where(e => starts.Contains(e.Timestamp)),
                    db.UploaderSnapshots.IncludingDeleted().Where(Named<UploaderSnapshotEntity>(selector)).Where(e => starts.Contains(e.Timestamp)),
                    token))
                .ToLookup(r => r.Timestamp);

            var opened = new List<(OpenedStatusOverride Span, bool IsDeleted)>();
            foreach (var row in spans)
            {
                var span = StateSpanMapper.ToDomainModel(row);
                if (span.IsOpenedByOneOf(snapshots[row.StartTimestamp], out var sent))
                    opened.Add((new OpenedStatusOverride(row.Id, span, sent), row.DeletedAt is not null));
            }

            var contested = await ContestedAsync(db, selector, [.. opened.Where(o => !o.IsDeleted).Select(o => o.Span.Id)], token);
            return [.. opened.Select(o => new PurgedOverride(o.Span, o.IsDeleted, contested.Contains(o.Span.Id)))];
        }, ct);
    }

    /// <summary>The live spans of <paramref name="ids"/> that are <see cref="PurgedOverride.Contested"/>.</summary>
    private static async Task<HashSet<Guid>> ContestedAsync(
        NocturneDbContext db, RecordSelector selector, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0)
            return [];

        // An open span needs an upper bound too, or the scan for each one has no end condition.
        var never = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        var aps = db.ApsSnapshots.Where(Not(Named<ApsSnapshotEntity>(selector)));
        var pumps = db.PumpSnapshots.Where(Not(Named<PumpSnapshotEntity>(selector)));
        var uploaders = db.UploaderSnapshots.Where(Not(Named<UploaderSnapshotEntity>(selector)));
        return await db.StateSpans
            .Where(s => ids.Contains(s.Id))
            .Where(s => aps.Any(a => a.Device == s.Source
                    && a.Timestamp >= s.StartTimestamp && a.Timestamp <= (s.EndTimestamp ?? never))
                || pumps.Any(p => p.Device == s.Source && p.Timestamp == s.StartTimestamp)
                || uploaders.Any(u => u.Device == s.Source && u.Timestamp == s.StartTimestamp))
            .Select(s => s.Id)
            .ToHashSetAsync(ct);
    }

    private static Expression<Func<T, bool>> Named<T>(RecordSelector selector)
        where T : ISourcedEntity, IWriterStamped =>
        SourceFilter.For<T>(selector, SourceFilter.For<T>);

    private static Expression<Func<T, bool>> Not<T>(Expression<Func<T, bool>> predicate) =>
        Expression.Lambda<Func<T, bool>>(Expression.Not(predicate.Body), predicate.Parameters);
}
