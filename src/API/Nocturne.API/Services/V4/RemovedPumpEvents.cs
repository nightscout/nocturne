using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories.V4;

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
    IStateSpanService spans, IDeviceEventRepository events, IPumpSnapshotRepository snapshots, IDeviceStatusService statuses)
{
    /// <summary>What a delete removed that the suspensions still have to follow.</summary>
    /// <param name="Resumes">The deleted resumes.</param>
    /// <param name="Suspensions">The deleted suspensions.</param>
    /// <param name="Reopened">The spans the deleted suspensions had ended, by row id.</param>
    internal sealed record Removed(
        IReadOnlyList<PumpModeSpanClock.Transition> Resumes, IReadOnlyList<StateSpan> Suspensions, IReadOnlyCollection<Guid> Reopened)
    {
        public static Removed None { get; } = new([], [], []);
    }

    /// <summary>The events among <paramref name="deviceEvents"/> the suspension fold reads.</summary>
    internal static IQueryable<DeviceEventEntity> Folded(IQueryable<DeviceEventEntity> deviceEvents) =>
        deviceEvents.Where(e => e.EventType == nameof(DeviceEventType.PumpSuspend) || e.EventType == nameof(DeviceEventType.PumpResume))
            .Where(DeviceEventRepository.ReadByTheSuspensionFold);

    /// <summary>
    /// Deletes the suspensions the suspends among the device events <paramref name="deleted"/> opened, less any still live.
    /// </summary>
    /// <remarks>
    /// The delete is the system's, whoever deleted the event: the event's own tombstone keeps it from coming back, and a
    /// span held against its key would stay away when the event is restored.
    /// </remarks>
    public static async Task<Removed> DeleteSuspensionsAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> deleted, string scope, DuplicateDelete copies,
        CancellationToken ct)
    {
        if (deleted.Count == 0)
            return Removed.None;

        Guid[] ids = [.. deleted];
        var removed = await Folded(db.DeviceEvents.IncludingDeleted().AsNoTracking().Where(e => e.DeletedAt != null && ids.Contains(e.Id)))
            .Select(e => new { e.EventType, e.Timestamp, e.SysCreatedAt, LegacyId = e.LegacyId! })
            .ToListAsync(ct);
        var resumes = removed.Where(e => e.EventType == nameof(DeviceEventType.PumpResume))
            .Select(e => new PumpModeSpanClock.Transition(e.Timestamp, e.SysCreatedAt)).ToList();
        string[] keys =
        [
            .. removed.Where(e => e.EventType == nameof(DeviceEventType.PumpSuspend))
                .SelectMany(e => PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfDeviceEvent(e.LegacyId)))
                .Distinct(StringComparer.Ordinal),
        ];
        if (keys.Length == 0)
            return new(resumes, [], []);

        var opened = db.StateSpans.Where(s => s.Category == nameof(StateSpanCategory.PumpMode) && keys.Contains(s.LegacyId!));
        var suspensions = await opened.AsNoTracking().ToListAsync(ct);
        var reopened = new HashSet<Guid>();
        if (suspensions.Count > 0)
            await db.AuditedSoftDeleteAsync(opened, new SystemAuditContext(), scope, copies, reopened, ct);
        return new(resumes, [.. suspensions.Select(StateSpanMapper.ToDomainModel)], reopened);
    }

    /// <summary>Settles the suspensions after the commit of the delete that removed <paramref name="removed"/>.</summary>
    /// <param name="removed">What the delete removed.</param>
    /// <param name="foldAgain">Folds stored suspend events again, by id, with the stored resumes after them.</param>
    /// <param name="origin">Whether the delete is live or a backfill import.</param>
    /// <param name="ct">Cancels the operation.</param>
    public async Task SettleAsync(
        Removed removed, Func<IReadOnlyCollection<Guid>, Task> foldAgain, WriteOrigin origin, CancellationToken ct)
    {
        foreach (var resume in removed.Resumes)
        {
            var at = resume.ReadAt.ToList();
            await EndAtTheNextRecordAsync(
                at.Min(), at.Max(),
                s => PumpModeSpanClock.EndedSuspension(s) && s.SupersededById is null
                    && s.EndTimestamp > s.StartTimestamp && resume.Ended(s),
                origin, ct);
        }

        foreach (var suspension in removed.Suspensions)
            await FoldCoveredAsync(suspension.StartTimestamp, suspension.EndTimestamp, foldAgain, origin, ct);
    }

    /// <summary>
    /// Ends each suspension around <paramref name="from"/> through <paramref name="through"/> that
    /// <paramref name="which"/> names at the first stored record after its start that ends it; open when none does.
    /// </summary>
    private async Task EndAtTheNextRecordAsync(
        DateTime from, DateTime through, Func<StateSpan, bool> which, WriteOrigin origin, CancellationToken ct)
    {
        var around = new SpanState(await spans.GetStateSpansAroundAsync(
            StateSpanCategory.PumpMode, from, through, [null], PumpModeSpanClock.FollowingRead, ct));
        var pumpModes = around[StateSpanCategory.PumpMode];
        var ended = pumpModes.Where(which).ToList();
        if (ended.Count == 0)
            return;

        await PumpSuspensionFold.ReadSpansAsync(
            spans, around, [], [], [.. ended.Select(s => s.StartTimestamp).Distinct()], ct);
        foreach (var span in ended)
        {
            span.EndTimestamp = null;
            var resumed = await EndOfNextEventAsync(span, ct);
            var status = await EndOfNextStatusAsync(span, ct);
            var end = TimeBounds.Earlier(resumed, status?.End);
            // The store ends an open span at the suspension after it.
            var next = new PumpSuspensionEnds(pumpModes, [], []).FirstStoredAfter(span);
            span.EndTimestamp = end < next || next is null ? end : null;
            if (status is { Expired: true } && resumed != end)
                span.MarkExpired();
        }

        await spans.UpdateStateSpansAsync(ended, origin, ct);
    }

    private async Task<DateTime?> EndOfNextEventAsync(StateSpan open, CancellationToken ct) =>
        (await events.GetFirstKeyedAfterAsync(DeviceEventType.PumpResume, [open.StartTimestamp], [], storedBy: null, ct))
            .FirstOrDefault() is { } next
            ? PumpModeSpanClock.EndAt(open, new(next.Timestamp, next.CreatedAt))
            : null;

    /// <summary>
    /// The end the first status after <paramref name="open"/> started that resumes gives it: one that says the pump
    /// delivers after one that says suspended. One that repeats that it delivers is no resume. When a suspended one
    /// expired before it, or with none after it (<see cref="ReportedSuspensions"/>), it is the end that gives, and the span
    /// expired there.
    /// </summary>
    private async Task<(DateTime End, bool Expired)?> EndOfNextStatusAsync(StateSpan open, CancellationToken ct)
    {
        PumpModeSpanClock.Transition? opener = PumpModeFolder.OpenerId(open) is { } id
            && (await snapshots.GetByIdsPastClampAsync([id], ct)).FirstOrDefault() is { } status
                ? PumpModeFolder.TransitionOf(status)
                : null;
        var next = await FirstDeliveringAfterAsync(opener?.SentAt ?? open.StartTimestamp, ct);
        if (next is not null
            && !(await snapshots.GetNearestReportingAsync(next.Timestamp, after: null, storedBy: null, ct)).Any(p => p.Suspended == true))
            next = await snapshots.GetFirstSuspendedAsync(next.Timestamp, before: null, ct) is { } suspended
                ? await FirstDeliveringAfterAsync(suspended.Timestamp, ct)
                : null;
        await foreach (var expiry in ExpiriesBeforeAsync(next?.Timestamp ?? DateTime.MaxValue, ct))
        {
            if (PumpModeSpanClock.EndAt(open, expiry, opener) is { } expired)
                return (expired, true);
        }

        return next is not null && PumpModeSpanClock.EndAt(open, PumpModeFolder.TransitionOf(next), opener) is { } end ? (end, false) : null;
    }

    /// <summary>
    /// The expiries of the suspended statuses in a row before <paramref name="until"/>, the time of the status that says
    /// the pump delivers, that no later one confirmed in time, oldest first.
    /// </summary>
    private async IAsyncEnumerable<PumpModeSpanClock.Transition> ExpiriesBeforeAsync(
        DateTime until, [EnumeratorCancellation] CancellationToken ct)
    {
        var run = (await snapshots.GetSuspendedRunAsync(until, storedBy: null, ct)).OrderBy(p => p.At).ToList();
        foreach (var (at, id) in run.Where((p, i) => (i + 1 < run.Count ? run[i + 1].At : until) - p.At > PumpSuspensionFold.Expiry))
        {
            if (await snapshots.GetFirstOfSilenceAsync(at, at + PumpSuspensionFold.Expiry, storedBy: null, ct) is { } first
                && (await snapshots.GetByIdsPastClampAsync([id], ct)).FirstOrDefault() is { } status)
                yield return PumpModeFolder.TransitionOf(new ReportedSuspensions.Expiry(status, first));
        }
    }

    private async Task<PumpSnapshot?> FirstDeliveringAfterAsync(DateTime after, CancellationToken ct) =>
        (await snapshots.GetFirstDeliveringAfterAsync([after], [], storedBy: null, ct)).FirstOrDefault();

    private async Task FoldCoveredAsync(
        DateTime start, DateTime? end, Func<IReadOnlyCollection<Guid>, Task> foldAgain, WriteOrigin origin, CancellationToken ct)
    {
        var inside = (await events.GetKeyedTimelineAsync(
                start, end ?? DateTime.MaxValue, [DeviceEventType.PumpSuspend], storedBy: null, ct))
            .Where(e => end is null || e.Timestamp < end)
            .Select(e => (e.Id, Keys: PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfDeviceEvent(e.LegacyId!))))
            .ToList();
        if (inside.Count > 0)
        {
            var held = await spans.GetTakenKeysAsync([.. inside.SelectMany(e => e.Keys)], ct);
            Guid[] covered = [.. inside.Where(e => !e.Keys.Any(held.Contains)).Select(e => e.Id)];
            if (covered.Length > 0)
                await foldAgain(covered);
        }

        if (await snapshots.GetFirstSuspendedAsync(start, end, ct) is not { } first)
            return;

        // Folded without the records after it, so it opens a suspension that is still to end.
        var opened = await statuses.ReplayPumpModesAsync([first.Id], origin, cancellationToken: ct);
        if (opened.Contains(PumpSuspensionSpanKeys.OfStatus(first.Id)))
            await EndAtTheNextRecordAsync(
                start, end ?? DateTime.MaxValue, s => s.OriginalId == PumpSuspensionSpanKeys.OfStatus(first.Id), origin, ct);
    }
}
