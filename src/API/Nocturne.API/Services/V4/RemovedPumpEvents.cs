using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Takes back what deleted Pump Suspend and Pump Resume events did to the pump suspensions
/// (<see cref="PumpSuspensionFold"/>). The suspension a deleted suspend opened goes with it, in its delete's
/// transaction (<see cref="DeleteSuspensionsAsync"/>). After the commit (<see cref="SettleAsync"/>) a suspension a
/// deleted resume ended ends at the next stored record that ends it, or is open, and what a deleted suspension covered
/// is folded again: the stored suspends and suspended statuses that opened nothing because it held their time.
/// </summary>
/// <remarks>
/// An end a person set at exactly a deleted resume's time reads as that resume's, as
/// <see cref="PumpSuspensionEnds.EndedByARecord"/> reads it.
/// </remarks>
internal sealed class RemovedPumpEvents(
    IStateSpanService spans, IDeviceEventRepository events, IPumpSnapshotRepository snapshots, IDeviceStatusDecomposer statuses)
{
    /// <summary>What a delete removed that the suspensions still have to follow.</summary>
    /// <param name="Resumes">The deleted resumes.</param>
    /// <param name="Suspensions">When the deleted suspensions ran.</param>
    internal sealed record Removed(
        IReadOnlyList<PumpModeSpanClock.Transition> Resumes, IReadOnlyList<(DateTime Start, DateTime? End)> Suspensions)
    {
        public static Removed None { get; } = new([], []);
    }

    /// <summary>The events among <paramref name="deviceEvents"/> the suspension fold reads.</summary>
    internal static IQueryable<DeviceEventEntity> Folded(IQueryable<DeviceEventEntity> deviceEvents) =>
        deviceEvents.Where(e => (e.EventType == nameof(DeviceEventType.PumpSuspend) || e.EventType == nameof(DeviceEventType.PumpResume))
            && e.CorrelationId != null && e.LegacyId != null && e.LegacyId != "");

    /// <summary>
    /// Deletes the suspensions the suspends among the device events <paramref name="deleted"/> opened, as
    /// <paramref name="audit"/>, in the caller's transaction.
    /// </summary>
    public static async Task<Removed> DeleteSuspensionsAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> deleted, IAuditContext audit, string scope, DuplicateDelete copies,
        CancellationToken ct)
    {
        if (deleted.Count == 0)
            return Removed.None;

        Guid[] ids = [.. deleted];
        var removed = await Folded(db.DeviceEvents.IncludingDeleted().AsNoTracking().Where(e => ids.Contains(e.Id)))
            .Select(e => new { e.EventType, e.Timestamp, e.SysCreatedAt, LegacyId = e.LegacyId! })
            .ToListAsync(ct);
        var resumes = removed.Where(e => e.EventType == nameof(DeviceEventType.PumpResume))
            .Select(e => new PumpModeSpanClock.Transition(e.Timestamp, e.SysCreatedAt)).ToList();
        string[] keys =
        [
            .. removed.Where(e => e.EventType == nameof(DeviceEventType.PumpSuspend))
                .SelectMany(e => PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfTreatment(e.LegacyId)))
                .Distinct(StringComparer.Ordinal),
        ];
        if (keys.Length == 0)
            return new(resumes, []);

        var opened = db.StateSpans.Where(s => s.Category == nameof(StateSpanCategory.PumpMode) && keys.Contains(s.LegacyId!));
        var ran = await opened.AsNoTracking().Select(s => new { s.StartTimestamp, s.EndTimestamp }).ToListAsync(ct);
        if (ran.Count > 0)
            await db.AuditedSoftDeleteAsync(opened, audit, scope, copies, ct);
        return new(resumes, [.. ran.Select(s => (s.StartTimestamp, s.EndTimestamp))]);
    }

    /// <summary>Settles the suspensions after the commit of the delete that removed <paramref name="removed"/>.</summary>
    /// <param name="removed">What the delete removed.</param>
    /// <param name="foldAgain">Folds stored suspend and resume events again, by id.</param>
    /// <param name="origin">Whether the delete is live or a backfill import.</param>
    /// <param name="ct">Cancels the operation.</param>
    public async Task SettleAsync(
        Removed removed, Func<IReadOnlyCollection<Guid>, Task> foldAgain, WriteOrigin origin, CancellationToken ct)
    {
        foreach (var resume in removed.Resumes)
            await EndAtTheNextRecordAsync(resume, origin, ct);
        foreach (var (start, end) in removed.Suspensions)
            await FoldCoveredAsync(start, end, foldAgain, origin, ct);
    }

    private async Task EndAtTheNextRecordAsync(PumpModeSpanClock.Transition resume, WriteOrigin origin, CancellationToken ct)
    {
        var at = resume.ReadAt.ToList();
        var around = new SpanState(await spans.GetStateSpansAroundAsync(
            StateSpanCategory.PumpMode, at.Min(), at.Max(), [null], PumpModeSpanClock.FollowingRead, ct));
        var pumpModes = around[StateSpanCategory.PumpMode];
        var ended = pumpModes.Where(s => PumpModeSpanClock.EndedSuspension(s) && s.SupersededById is null
            && s.EndTimestamp > s.StartTimestamp && resume.Ended(s)).ToList();
        if (ended.Count == 0)
            return;

        await PumpSuspensionFold.ReadSpansAsync(
            spans, around, [], [], [.. ended.Select(s => s.StartTimestamp).Distinct()], ct);
        foreach (var span in ended)
        {
            span.EndTimestamp = null;
            var end = TimeBounds.Earlier(await EndOfNextEventAsync(span, ct), await EndOfNextStatusAsync(span, ct));
            // The store ends an open span at the suspension after it.
            var next = new PumpSuspensionEnds(pumpModes, [], []).FirstStoredAfter(span);
            span.EndTimestamp = end < next || next is null ? end : null;
        }

        await spans.UpdateStateSpansAsync(ended, origin, ct);
    }

    private async Task<DateTime?> EndOfNextEventAsync(StateSpan open, CancellationToken ct) =>
        (await events.GetFirstDecomposedAfterAsync(DeviceEventType.PumpResume, [open.StartTimestamp], [], storedBy: null, ct))
            .FirstOrDefault() is { } next
            ? PumpModeSpanClock.EndAt(open, new(next.Timestamp, next.CreatedAt))
            : null;

    /// <summary>
    /// The end the first delivering status after <paramref name="open"/> started gives it, when the status before that
    /// one says suspended: one that repeats that the pump delivers is no resume.
    /// </summary>
    private async Task<DateTime?> EndOfNextStatusAsync(StateSpan open, CancellationToken ct)
    {
        PumpModeSpanClock.Transition? opener = DeviceStatusDecomposer.OpenerId(open) is { } id
            && (await snapshots.GetByIdsPastClampAsync([id], ct)).FirstOrDefault() is { } status
                ? DeviceStatusDecomposer.TransitionOf(status)
                : null;
        var next = (await snapshots.GetFirstDeliveringAfterAsync(
            [opener?.SentAt ?? open.StartTimestamp], [], storedBy: null, ct)).FirstOrDefault();
        if (next is null
            || !(await snapshots.GetNearestReportingAsync(next.Timestamp, after: null, storedBy: null, ct)).Any(p => p.Suspended == true))
            return null;

        return PumpModeSpanClock.EndAt(open, DeviceStatusDecomposer.TransitionOf(next), opener);
    }

    private async Task FoldCoveredAsync(
        DateTime start, DateTime? end, Func<IReadOnlyCollection<Guid>, Task> foldAgain, WriteOrigin origin, CancellationToken ct)
    {
        var inside = (await events.GetDecomposedTimelineAsync(
                start, end ?? DateTime.MaxValue, [DeviceEventType.PumpSuspend], storedBy: null, ct))
            .Where(e => end is null || e.Timestamp < end)
            .Select(e => (e.Id, Keys: PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfTreatment(e.LegacyId!))))
            .ToList();
        if (inside.Count > 0)
        {
            var held = await spans.GetTakenKeysAsync([.. inside.SelectMany(e => e.Keys)], ct);
            Guid[] covered = [.. inside.Where(e => !e.Keys.Any(held.Contains)).Select(e => e.Id)];
            if (covered.Length > 0)
                await foldAgain(covered);
        }

        if (await snapshots.GetFirstSuspendedAsync(start, end, ct) is not { } suspended)
            return;
        var delivering = await snapshots.GetFirstDeliveringAfterAsync([suspended.Timestamp], [], storedBy: null, ct);
        await statuses.ReplayPumpModesAsync([suspended.Id, .. delivering.Select(p => p.Id)], origin, ct: ct);
    }
}
