using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Takes back what deleted Pump Suspend and Pump Resume events did to the pump suspensions
/// (<see cref="PumpSuspensionFold"/>). The suspension a deleted suspend opened goes with it, in its delete's
/// transaction (<see cref="DeleteSuspensionsAsync"/>). After the commit (<see cref="SettleAsync"/>) a suspension a
/// deleted resume ended ends at the next stored record that ends it, or is open, and what a deleted suspension covered
/// is folded again: the stored suspends and suspended statuses that opened nothing because it held their time.
/// An event whose time was corrected is taken back at the old time in the same way (<see cref="MoveAsync"/>), one that was
/// given another type as if it was deleted (<see cref="TakeBackAsync"/>), and so is a device status that is gone or
/// says something else (<see cref="SettleStatusAsync"/>).
/// </summary>
/// <remarks>
/// An end a person set at exactly a deleted resume's time reads as that resume's, as
/// <see cref="PumpSuspensionEnds.EndedByARecord"/> reads it.
/// </remarks>
internal sealed class RemovedPumpEvents(
    IStateSpanService spans, IDeviceEventRepository events, IPumpSnapshotRepository snapshots, PumpModeFolder statuses)
{
    /// <summary>What a delete removed that the suspensions still have to follow.</summary>
    /// <param name="Resumes">The deleted resumes.</param>
    /// <param name="Suspensions">The deleted suspensions.</param>
    /// <param name="Reopened">The spans the deleted suspensions had ended, by row id.</param>
    internal sealed record Removed(
        IReadOnlyList<PumpModeSpanClock.Transition> Resumes, IReadOnlyList<StateSpan> Suspensions, IReadOnlyCollection<Guid> Reopened)
    {
        public static Removed None { get; } = new([], [], []);

        /// <summary>The keys the deleted suspends open a suspension under.</summary>
        public IReadOnlyCollection<string> Keys { get; init; } = [];

        /// <summary>The suspensions that keep their end although a deleted resume may have given it, by row id.</summary>
        public IReadOnlySet<Guid> KeptEnds { get; init; } = new HashSet<Guid>();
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
    public static Task<Removed> DeleteSuspensionsAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> deleted, string scope, DuplicateDelete copies,
        CancellationToken ct) =>
        DeleteOpenedAsync(
            db, deleted, (opened, reopened) => DeleteAsSystemAsync(db, opened, scope, copies, reopened, ct), ct);

    /// <summary>
    /// As <see cref="DeleteSuspensionsAsync"/>, for events their source deleted: a suspension a person edited stays, and so does another source's copy.
    /// Neither one that a person edited nor one that a source reported itself loses its end with a resume.
    /// </summary>
    public static async Task<Removed> WithdrawSuspensionsAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> deleted, string scope, DateTime? auditedSince, CancellationToken ct)
    {
        var removed = await DeleteOpenedAsync(
            db, deleted,
            (opened, reopened) => StateSpanWithdrawal.DeleteUneditedAsync(
                db, opened, auditedSince, new SystemAuditContext(), scope, reopened, ct),
            ct);

        var kept = new HashSet<Guid>();
        foreach (var resume in removed.Resumes)
        {
            var (from, to) = (resume.ReadAt.Min().AddMilliseconds(-1), resume.ReadAt.Max().AddMilliseconds(1));
            var ended = db.StateSpans.Where(s =>
                s.Category == nameof(StateSpanCategory.PumpMode) && s.EndTimestamp >= from && s.EndTimestamp <= to);
            kept.UnionWith(await StateSpanWithdrawal.EditedAsync(db, ended, auditedSince, ct));
            kept.UnionWith(await ended
                .Where(s => s.LegacyId == null
                    || (!s.LegacyId.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix)
                        && !s.LegacyId.StartsWith(PumpSuspensionSpanKeys.StatusPrefix)))
                .Select(s => s.Id).ToListAsync(ct));
        }

        return removed with { KeptEnds = kept };
    }

    private static async Task<Removed> DeleteOpenedAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> deleted,
        Func<IQueryable<StateSpanEntity>, ISet<Guid>, Task<IReadOnlyList<StateSpanEntity>>> delete, CancellationToken ct)
    {
        if (deleted.Count == 0)
            return Removed.None;

        Guid[] ids = [.. deleted];
        var removed = await Folded(db.DeviceEvents.IncludingDeleted().AsNoTracking().Where(e => e.DeletedAt != null && ids.Contains(e.Id)))
            .Select(e => new { e.EventType, e.Timestamp, e.SysCreatedAt, LegacyId = e.LegacyId! })
            .ToListAsync(ct);
        var resumes = removed.Where(e => e.EventType == nameof(DeviceEventType.PumpResume))
            .Select(e => new PumpModeSpanClock.Transition(e.Timestamp, e.SysCreatedAt)).ToList();
        return await DeleteKeyedAsync(
            db, resumes,
            removed.Where(e => e.EventType == nameof(DeviceEventType.PumpSuspend)).Select(e => PumpSuspensionSpanKeys.OfDeviceEvent(e.LegacyId)),
            delete);
    }

    private static async Task<Removed> DeleteKeyedAsync(
        NocturneDbContext db, IReadOnlyList<PumpModeSpanClock.Transition> resumes, IEnumerable<string> openedUnder,
        Func<IQueryable<StateSpanEntity>, ISet<Guid>, Task<IReadOnlyList<StateSpanEntity>>> delete)
    {
        string[] keys = [.. openedUnder.SelectMany(PumpSuspensionSpanKeys.LookupForms).Distinct(StringComparer.Ordinal)];
        if (keys.Length == 0)
            return new(resumes, [], []);

        var opened = db.StateSpans.Where(s => s.Category == nameof(StateSpanCategory.PumpMode) && keys.Contains(s.LegacyId!));
        var reopened = new HashSet<Guid>();
        var suspensions = await delete(opened, reopened);
        return new(resumes, [.. suspensions.Select(StateSpanMapper.ToDomainModel)], reopened) { Keys = keys };
    }

    /// <summary>
    /// <paramref name="removed"/>, a history-clamped writer's delete, with the suspensions under its keys that the clamp hid
    /// from it, which this deletes: a record in the window can have opened one that ended before it.
    /// </summary>
    /// <param name="db">A context with no clamp.</param>
    /// <param name="removed">What the delete removed.</param>
    /// <param name="scope">What names the delete in the audit log.</param>
    /// <param name="ct">Cancels the write.</param>
    public static async Task<Removed> WithHiddenAsync(NocturneDbContext db, Removed removed, string scope, CancellationToken ct)
    {
        var hidden = await DeleteKeyedAsync(
            db, [], removed.Keys, (opened, reopened) => DeleteAsSystemAsync(db, opened, scope, DuplicateDelete.PromoteSurvivor, reopened, ct));
        return removed with
        {
            Suspensions = [.. removed.Suspensions, .. hidden.Suspensions],
            Reopened = [.. removed.Reopened, .. hidden.Reopened],
        };
    }

    /// <summary>
    /// As <see cref="DeleteSuspensionsAsync"/>, for stored events that no longer are the suspends and resumes
    /// <paramref name="events"/> says they were.
    /// </summary>
    public static Task<Removed> TakeBackAsync(
        NocturneDbContext db, IReadOnlyCollection<DeviceEvent> events, string scope, CancellationToken ct) =>
        DeleteKeyedAsync(
            db, [.. events.Where(e => e.EventType == DeviceEventType.PumpResume).Select(ClockOf)],
            events.Where(e => e.EventType == DeviceEventType.PumpSuspend).Select(e => PumpSuspensionSpanKeys.OfDeviceEvent(e.LegacyId!)),
            (opened, reopened) => DeleteAsSystemAsync(db, opened, scope, DuplicateDelete.EveryCopy, reopened, ct));

    /// <summary>As <see cref="DeleteSuspensionsAsync"/>, for the suspensions under <paramref name="keys"/>, less those a person edited.</summary>
    public static Task<Removed> DeleteUneditedAsync(
        NocturneDbContext db, IReadOnlyCollection<string> keys, string scope, CancellationToken ct) =>
        DeleteKeyedAsync(
            db, [], keys,
            (opened, reopened) => StateSpanWithdrawal.DeleteUneditedAsync(
                db, opened, auditedSince: null, new SystemAuditContext(), scope, reopened, ct));

    /// <summary>As <see cref="DeleteSuspensionsAsync"/>, for the pump snapshots <paramref name="statuses"/>.</summary>
    public static Task<Removed> DeleteStatusSuspensionsAsync(
        NocturneDbContext db, IEnumerable<PumpSnapshot> statuses, string scope, CancellationToken ct) =>
        DeleteKeyedAsync(
            db, [], statuses.Where(p => p.SaysSuspended() == true).Select(p => PumpSuspensionSpanKeys.OfStatus(p.Id)),
            (opened, reopened) => DeleteAsSystemAsync(db, opened, scope, DuplicateDelete.PromoteSurvivor, reopened, ct));

    private static async Task<IReadOnlyList<StateSpanEntity>> DeleteAsSystemAsync(
        NocturneDbContext db, IQueryable<StateSpanEntity> opened, string scope, DuplicateDelete copies, ISet<Guid> reopened, CancellationToken ct)
    {
        var suspensions = await opened.AsNoTracking().ToListAsync(ct);
        if (suspensions.Count > 0)
            await db.AuditedSoftDeleteAsync(opened, new SystemAuditContext(), scope, copies, reopened, ct: ct);
        return suspensions;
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
                    && s.EndTimestamp > s.StartTimestamp && resume.Ended(s)
                    && !(s.RecordId is { } id && removed.KeptEnds.Contains(id)),
                origin, ct);
        }

        foreach (var suspension in removed.Suspensions)
        {
            await StartWhereSuspendedAsync(suspension.StartTimestamp, suspension.EndTimestamp, origin, ct);
            await FoldCoveredAsync(suspension.StartTimestamp, suspension.EndTimestamp, foldAgain, origin, ct);
        }
    }

    /// <summary>
    /// Settles the suspensions after the pump snapshot <paramref name="gone"/> was deleted, or says something else since,
    /// as if it had never come: the suspension it opened is <paramref name="removed"/>, one whose end it or the silence it
    /// was in gave ends at the next stored record that ends it, and the next snapshot that says is folded again, since
    /// <paramref name="gone"/> was its prior.
    /// </summary>
    /// <param name="gone">The snapshot, as it was.</param>
    /// <param name="removed">What the delete of its suspension removed.</param>
    /// <param name="foldAgain">As for <see cref="SettleAsync"/>.</param>
    /// <param name="origin">Whether the delete is live or a backfill import.</param>
    /// <param name="ct">Cancels the operation.</param>
    public async Task SettleStatusAsync(
        PumpSnapshot gone, Removed removed, Func<IReadOnlyCollection<Guid>, Task> foldAgain, WriteOrigin origin, CancellationToken ct)
    {
        var around = await snapshots.GetNearestReportingAsync(gone.Timestamp, gone.Timestamp, storedBy: null, ct);
        PumpSnapshot? FirstOf(IEnumerable<PumpSnapshot> dated) => dated.OrderBy(p => p.Id).FirstOrDefault();
        var before = FirstOf(around.Where(p => p.Timestamp < gone.Timestamp));
        var after = FirstOf(around.Where(p => p.Timestamp > gone.Timestamp));

        // What the snapshot, or the next one that says, gave as a resume. The end of an expiry is known by its mark and
        // that it lies in the silence.
        PumpModeSpanClock.Transition[] resumes =
            [.. new[] { gone, after }.OfType<PumpSnapshot>().Where(p => p.SaysSuspended() != true).Select(PumpModeFolder.TransitionOf)];
        var silentFrom = (before ?? gone).Timestamp;
        bool InTheSilence(StateSpan s) =>
            s.EndedByExpiry() && s.EndTimestamp >= silentFrom && !(s.EndTimestamp > after?.Timestamp);
        bool OpenPastIt(StateSpan s) =>
            s.EndTimestamp is null && gone.SaysSuspended() == true && s.StartTimestamp <= PumpModeFolder.TransitionOf(gone).At;
        await EndAtTheNextRecordAsync(
            resumes.SelectMany(r => r.ReadAt).Append(silentFrom).Min(),
            resumes.SelectMany(r => r.ReadAt).Append(gone.Timestamp).Max(),
            s => PumpModeLines.IsSuspension(s.State) && s.SupersededById is null && OpenedByAFold(s)
                && (OpenPastIt(s) || (s.EndTimestamp > s.StartTimestamp && (InTheSilence(s) || resumes.Any(r => r.Ended(s))))),
            origin, ct);

        await SettleAsync(removed, foldAgain, origin, ct);
        if (after is null)
            return;
        // A person who deleted the suspension of its run said that the pump was not suspended then.
        var key = PumpSuspensionSpanKeys.OfStatus(gone.Id);
        if (after.SaysSuspended() != true || !(await spans.GetDeletedPumpSuspensionsAsync([key], ct)).Contains(key))
            await FoldStatusAsync(after, origin, ct);
    }

    /// <summary>Whether a fold opened <paramref name="span"/>, not another source, whose span only it ends.</summary>
    private static bool OpenedByAFold(StateSpan span) =>
        PumpSuspensionSpanKeys.IsOfStatus(span)
        || span.OriginalId?.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix, StringComparison.Ordinal) == true;

    /// <summary>A suspend or resume, as it was, that is or is about to be stored at the time <paramref name="To"/>.</summary>
    internal readonly record struct Moved(DeviceEvent Stored, DateTime To);

    /// <summary>Time a suspension no longer covers, to its end or with none.</summary>
    internal readonly record struct Uncovered(DateTime From, DateTime? Until);

    /// <summary>
    /// Moves what the events <paramref name="moved"/> gave the pump suspensions, before or after the events are written. The
    /// suspension a suspend opened starts where the suspend now is, and ends at a stored record its earlier start now
    /// precedes. An end that a moved event gave, or that the new start is past, is given again by the first record after
    /// the start that ends it. A time a person set stays.
    /// </summary>
    /// <remarks>
    /// Each event is a correction of its own, unlike those of <see cref="TreatmentDecomposer.MovePumpSuspensionsAsync"/>,
    /// where a connector reads its clock anew and a suspension keeps its length until the event that ends it is read too.
    /// Run again after a write that failed, it moves nothing twice.
    /// </remarks>
    /// <returns>The time to fold again with <see cref="FoldUncoveredAsync"/> once the events are written.</returns>
    public async Task<IReadOnlyList<Uncovered>> MoveAsync(IReadOnlyList<Moved> moved, WriteOrigin origin, CancellationToken ct)
    {
        if (moved.Count == 0)
            return [];

        var starts = moved.Where(m => m.Stored.EventType == DeviceEventType.PumpSuspend)
            .SelectMany(m => PumpSuspensionSpanKeys.LookupForms(PumpSuspensionSpanKeys.OfDeviceEvent(m.Stored.LegacyId!))
                .Select(key => (Key: key, From: ClockOf(m.Stored).At, To: ClockOf(m).At)))
            .DistinctBy(m => m.Key, StringComparer.Ordinal)
            .ToDictionary(m => m.Key, StringComparer.Ordinal);
        var resumes = moved.Where(m => m.Stored.EventType == DeviceEventType.PumpResume)
            .Select(m => (From: ClockOf(m.Stored), To: ClockOf(m))).ToList();

        var at = moved.SelectMany(m => ClockOf(m.Stored).ReadAt.Append(ClockOf(m).At)).ToList();
        var around = new SpanState(await spans.GetStateSpansAroundAsync(
            StateSpanCategory.PumpMode, at.Min().AddMilliseconds(-1), at.Max(), [null], PumpModeSpanClock.FollowingRead, ct));
        var changed = new List<(StateSpan Span, DateTime Start, DateTime? End)>();
        var toEnd = new List<StateSpan>();
        var startedEarlier = new List<(StateSpan Span, DateTime Start, DateTime? End, string? By, bool Expired)>();
        foreach (var span in around[StateSpanCategory.PumpMode].Where(s => PumpModeLines.IsSuspension(s.State)))
        {
            var (start, end) = (span.StartTimestamp, span.EndTimestamp);
            var endedByAMoved = PumpModeSpanClock.EndedSuspension(span) && end > start
                && (span.SupersededById is null ? resumes.Any(r => r.From.Ended(span)) : starts.Values.Any(s => s.From == end));
            if (span.OriginalId is { } key && starts.TryGetValue(key, out var own) && own.From == start)
                span.StartTimestamp = own.To;
            if (endedByAMoved || (span.StartTimestamp != start && (end <= span.StartTimestamp || end == start)))
                toEnd.Add(span);
            else if (span.StartTimestamp < start)
                startedEarlier.Add((span, start, end, span.SupersededById, span.EndedByExpiry()));
            else if (span.StartTimestamp == start)
                continue;
            changed.Add((span, start, end));
        }

        if (changed.Count == 0)
            return [];

        Guid[] moving = [.. moved.Select(m => m.Stored.Id)];
        PumpModeSpanClock.Transition[] resumesAt = [.. resumes.Select(r => r.To)];
        // The store ends some of them at the suspension after, so the span does not say when.
        var endsNow = new Dictionary<StateSpan, DateTime?>(ReferenceEqualityComparer.Instance);
        foreach (var (span, end) in toEnd.Zip(await EndAtTheNextRecordAsync(around, toEnd, moving, resumesAt, ct)))
            endsNow[span] = end;
        var ends = await EndAtTheNextRecordAsync(around, [.. startedEarlier.Select(e => e.Span)], moving, resumesAt, ct);
        foreach (var ((span, start, end, by, expired), next) in startedEarlier.Zip(ends))
        {
            // Past its old start the suspension ends as it did: nothing there changed, and a person may have set that end.
            var endsSooner = next <= start;
            if (!endsSooner)
            {
                (span.EndTimestamp, span.SupersededById) = (end, by);
                if (expired)
                    span.MarkExpired();
            }

            endsNow[span] = endsSooner ? next : end;
        }

        // One that a moved suspension now starts inside is left for the store to end there: the two would count the time twice.
        foreach (var covering in around[StateSpanCategory.PumpMode].Where(s => PumpModeSpanClock.EndedSuspension(s)
            && changed.All(c => c.Span != s)
            && changed.Any(c => s.StartTimestamp < c.Span.StartTimestamp && s.EndTimestamp > c.Span.StartTimestamp
                && endsNow.GetValueOrDefault(c.Span, c.End) != c.Span.StartTimestamp)).ToList())
        {
            changed.Add((covering, covering.StartTimestamp, covering.EndTimestamp));
            endsNow[covering] = covering.EndTimestamp;
            (covering.EndTimestamp, covering.SupersededById) = (null, null);
        }

        await spans.UpdateStateSpansAsync([.. changed.Select(c => c.Span)], origin, ct);
        return [.. changed.SelectMany(c => UncoveredBy(c, endsNow.GetValueOrDefault(c.Span, c.End)))];
    }

    /// <summary>What <paramref name="was"/> covered and its span, which now ends at <paramref name="endsNow"/>, no longer does.</summary>
    private static IEnumerable<Uncovered> UncoveredBy((StateSpan Span, DateTime Start, DateTime? End) was, DateTime? endsNow)
    {
        var (span, start, end) = was;
        if (span.StartTimestamp > start)
            yield return new(start, TimeBounds.Earlier(span.StartTimestamp, end));
        if (endsNow is { } ends && (end is null || ends < end))
            yield return new(TimeBounds.Later(ends, start), end);
    }

    /// <summary>Folds again what the suspensions gave up in <see cref="MoveAsync"/>, once the events are written.</summary>
    public async Task FoldUncoveredAsync(
        IReadOnlyList<Uncovered> uncovered, Func<IReadOnlyCollection<Guid>, Task> foldAgain, WriteOrigin origin, CancellationToken ct)
    {
        foreach (var (from, until) in uncovered)
        {
            await StartWhereSuspendedAsync(from, until, origin, ct);
            await FoldCoveredAsync(from, until, foldAgain, origin, ct);
        }
    }

    /// <summary>
    /// Moves back to its own suspend each suspension the fold started at <paramref name="until"/>, past the suspension that
    /// covered that suspend (<see cref="PumpSuspensionEnds.StartPastEnded"/>), now that nothing covers the time from
    /// <paramref name="from"/>.
    /// </summary>
    private async Task StartWhereSuspendedAsync(DateTime from, DateTime? until, WriteOrigin origin, CancellationToken ct)
    {
        if (until is not { } end)
            return;

        var around = new SpanState(await spans.GetStateSpansAroundAsync(
            StateSpanCategory.PumpMode, from, end, [null], PumpModeSpanClock.FollowingRead, ct));
        var suspensions = around[StateSpanCategory.PumpMode].Where(s => PumpModeLines.IsSuspension(s.State)).ToList();
        var moved = suspensions.Where(s => s.StartTimestamp == end && s.EndTimestamp > end
            && s.OriginalId?.StartsWith(PumpSuspensionSpanKeys.DeviceEventPrefix, StringComparison.Ordinal) == true).ToList();
        if (moved.Count == 0)
            return;

        var suspends = (await events.GetByLegacyIdsPastClampAsync(
                moved.Select(s => s.OriginalId![PumpSuspensionSpanKeys.DeviceEventPrefix.Length..]), ct))
            .Where(e => PumpSuspensionEvents.Reads(e) && e.EventType == DeviceEventType.PumpSuspend)
            .ToLookup(e => LegacyIdCase.Stored(e.LegacyId)!, e => ClockOf(e).At, StringComparer.Ordinal);
        var back = new List<StateSpan>();
        foreach (var span in moved)
        {
            var at = suspends[LegacyIdCase.Stored(span.OriginalId![PumpSuspensionSpanKeys.DeviceEventPrefix.Length..])!]
                .Where(own => own >= from && own < end).Order().Cast<DateTime?>().FirstOrDefault();
            if (at is not { } own || suspensions.Any(s => s != span && s.StartTimestamp <= own && !(s.EndTimestamp <= own)))
                continue;
            span.StartTimestamp = own;
            back.Add(span);
        }

        if (back.Count == 0)
            return;
        await EndAtTheNextRecordAsync(around, back, [], [], ct);
        await spans.UpdateStateSpansAsync(back, origin, ct);
    }

    private static PumpModeSpanClock.Transition ClockOf(DeviceEvent stored) => new(stored.Timestamp, stored.CreatedAt);

    private static PumpModeSpanClock.Transition ClockOf(Moved moved) => new(moved.To, moved.Stored.CreatedAt);

    /// <summary>
    /// Ends again each suspension that a delivering status ended while <paramref name="resume"/>, dated inside it and now
    /// restored, was deleted. The fold of events takes such an end for one a person set, so it would not cut it.
    /// </summary>
    /// <returns>The time they gave up, to fold again with <see cref="FoldUncoveredAsync"/>.</returns>
    public async Task<IReadOnlyList<Uncovered>> EndAtRestoredAsync(DeviceEvent resume, WriteOrigin origin, CancellationToken ct)
    {
        var at = ClockOf(resume).At;
        if (await FirstDeliveringAfterAsync(at, ct) is not { } status)
            return [];
        var ending = PumpModeFolder.TransitionOf(status);
        return await EndAtTheNextRecordAsync(
            at, at,
            s => PumpModeSpanClock.EndedSuspension(s) && s.SupersededById is null && OpenedByAFold(s)
                && s.StartTimestamp < at && s.EndTimestamp > at && ending.Ended(s),
            origin, ct);
    }

    /// <summary>Ends <paramref name="suspensions"/>, stored ones, at the first stored record after each start that ends it.</summary>
    public async Task EndAgainAsync(IReadOnlyList<StateSpan> suspensions, WriteOrigin origin, CancellationToken ct)
    {
        var ids = suspensions.Select(s => s.RecordId).ToHashSet();
        await EndAtTheNextRecordAsync(
            suspensions.Min(s => s.StartTimestamp), suspensions.Max(s => s.StartTimestamp), s => ids.Contains(s.RecordId), origin, ct);
    }

    /// <summary>
    /// Ends each suspension around <paramref name="from"/> through <paramref name="through"/> that
    /// <paramref name="which"/> names at the first stored record after its start that ends it; open when none does.
    /// </summary>
    /// <returns>The time each no longer covers.</returns>
    private async Task<IReadOnlyList<Uncovered>> EndAtTheNextRecordAsync(
        DateTime from, DateTime through, Func<StateSpan, bool> which, WriteOrigin origin, CancellationToken ct)
    {
        var around = new SpanState(await spans.GetStateSpansAroundAsync(
            StateSpanCategory.PumpMode, from, through, [null], PumpModeSpanClock.FollowingRead, ct));
        var pumpModes = around[StateSpanCategory.PumpMode];
        var ended = pumpModes.Where(which).ToList();
        if (ended.Count == 0)
            return [];

        var was = ended.Select(s => (Span: s, Start: s.StartTimestamp, End: s.EndTimestamp)).ToList();
        var ends = await EndAtTheNextRecordAsync(around, ended, [], [], ct);
        await spans.UpdateStateSpansAsync(ended, origin, ct);
        return [.. was.Zip(ends).SelectMany(e => UncoveredBy(e.First, e.Second))];
    }

    /// <summary>
    /// Gives each of <paramref name="ended"/>, spans of <paramref name="around"/>, the end the first record after its
    /// start gives it; none when no record does. The events <paramref name="moving"/> are read at the times they are
    /// about to have, <paramref name="resumes"/>, and not where they are stored.
    /// </summary>
    /// <returns>When each ends, by the store's end of an open one at the suspension after it too.</returns>
    private async Task<IReadOnlyList<DateTime?>> EndAtTheNextRecordAsync(
        SpanState around, IReadOnlyList<StateSpan> ended, IReadOnlyCollection<Guid> moving,
        IReadOnlyCollection<PumpModeSpanClock.Transition> resumes, CancellationToken ct)
    {
        if (ended.Count == 0)
            return [];

        var ends = new List<DateTime?>(ended.Count);
        var pumpModes = around[StateSpanCategory.PumpMode];
        await PumpSuspensionFold.ReadSpansAsync(
            spans, around, [], [], [.. ended.Select(s => s.StartTimestamp).Distinct()], ct);
        foreach (var span in ended)
        {
            (span.EndTimestamp, span.SupersededById) = (null, null);
            var resumed = await EndOfNextEventAsync(span, moving, resumes, ct);
            var status = await EndOfNextStatusAsync(span, ct);
            var end = TimeBounds.Earlier(resumed, status?.End);
            // The store ends an open span at the suspension after it.
            var next = new PumpSuspensionEnds(pumpModes, [], []).FirstStoredAfter(span);
            span.EndTimestamp = end < next || next is null ? end : null;
            if (status is { Expired: true } && resumed != end)
                span.MarkExpired();
            ends.Add(TimeBounds.Earlier(end, next));
        }

        return ends;
    }

    private async Task<DateTime?> EndOfNextEventAsync(
        StateSpan open, IReadOnlyCollection<Guid> moving, IReadOnlyCollection<PumpModeSpanClock.Transition> resumes, CancellationToken ct)
    {
        var stored = await events.GetFirstKeyedAfterAsync(
            DeviceEventType.PumpResume, [open.StartTimestamp], moving, storedBy: null, ct);
        return stored.Select(ClockOf).Concat(resumes).Where(r => r.At > open.StartTimestamp).OrderBy(r => r.At)
            .Select(r => PumpModeSpanClock.EndAt(open, r)).FirstOrDefault();
    }

    /// <summary>
    /// The end the first status after <paramref name="open"/> started that resumes gives it: one that says the pump
    /// delivers after one that says suspended. One that repeats that it delivers is no resume. When a suspended one
    /// expired before it, or with none after it (<see cref="ReportedSuspensions"/>), it is the end that gives, and the span
    /// expired there. So did one that the status ends without saying when the pump resumed
    /// (<see cref="PumpSuspensions.Confirmed"/>).
    /// </summary>
    private async Task<(DateTime End, bool Expired)?> EndOfNextStatusAsync(StateSpan open, CancellationToken ct)
    {
        PumpModeSpanClock.Transition? opener = PumpModeFolder.OpenerId(open) is { } id
            && (await snapshots.GetByIdsPastClampAsync([id], ct)).FirstOrDefault() is { } status
                ? PumpModeFolder.TransitionOf(status)
                : null;
        var next = await FirstDeliveringAfterAsync(opener?.SentAt ?? open.StartTimestamp, ct);
        if (next is not null
            && !(await snapshots.GetNearestReportingAsync(next.Timestamp, after: null, storedBy: null, ct)).Any(p => p.SaysSuspended() == true))
            next = await snapshots.GetFirstSuspendedAsync(next.Timestamp, before: null, ct) is { } suspended
                ? await FirstDeliveringAfterAsync(suspended.Timestamp, ct)
                : null;
        await foreach (var expiry in ExpiriesBeforeAsync(next?.Timestamp ?? DateTime.MaxValue, ct))
        {
            if (PumpModeSpanClock.EndAt(open, expiry, opener) is { } expired)
                return (expired, true);
        }

        if (next is null)
            return null;

        var last = (await snapshots.GetNearestReportingAsync(next.Timestamp, after: null, storedBy: null, ct))
            .Where(p => p.SaysSuspended() == true && p.Timestamp < next.Timestamp).MaxBy(p => p.Timestamp);
        var resume = PumpModeFolder.ResumeOf(next, last);
        if (resume.SuspendedAt is not null)
            resume = resume with { SuspendedSince = await SuspendedRun.SinceAsync(snapshots, last!.Timestamp, storedBy: null, ct) };
        return PumpModeSpanClock.EndAt(open, resume, opener) is { } end ? (end, resume.SuspendedAt is not null) : null;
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
                yield return PumpModeFolder.TransitionOf(new ReportedSuspensions.Expiry(status, first)) with
                {
                    SuspendedSince = await SuspendedRun.SinceAsync(snapshots, at, storedBy: null, ct),
                };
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
            var covered = inside.Where(e => !e.Keys.Any(held.Contains)).ToList();
            if (covered.Count > 0)
            {
                await foldAgain([.. covered.Select(e => e.Id)]);
                // The fold of events reads no statuses, so one that a status ends is open or ends too late.
                var keys = covered.SelectMany(e => e.Keys).ToHashSet(StringComparer.Ordinal);
                await EndAtTheNextRecordAsync(
                    start, end ?? DateTime.MaxValue,
                    s => s.EndTimestamp != s.StartTimestamp && PumpModeLines.IsSuspension(s.State) && s.OriginalId is { } key && keys.Contains(key),
                    origin, ct);
            }
        }

        if (await snapshots.GetFirstSuspendedAsync(start, end, ct) is not { } first)
            return;

        await FoldStatusAsync(first, origin, ct);
    }

    /// <summary>
    /// Folds the stored snapshot <paramref name="status"/> as if it arrived now. It is folded without the records after it,
    /// so what it opens is still to end.
    /// </summary>
    private async Task FoldStatusAsync(PumpSnapshot status, WriteOrigin origin, CancellationToken ct)
    {
        var key = PumpSuspensionSpanKeys.OfStatus(status.Id);
        var folded = await statuses.FoldAndWriteAsync([status], origin, ct, storedBefore: true);
        if (folded.Opened.FirstOrDefault(s => s.OriginalId == key) is { } opened)
            await EndAtTheNextRecordAsync(
                opened.StartTimestamp, opened.StartTimestamp, s => s.OriginalId == key, origin, ct);
    }
}
