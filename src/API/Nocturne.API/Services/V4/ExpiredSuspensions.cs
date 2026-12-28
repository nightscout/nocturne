using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The suspensions that expired (<see cref="ReportedSuspensions"/>) before a batch arrived, told by the end they have and
/// the stored statuses, since only one marked (<see cref="StateSpanMetadataExtensions.EndedByExpiry"/>) says what ended
/// it, and none says which status did. A status that arrives after such an end can contradict it.
/// </summary>
/// <remarks>
/// <para>A status that says suspended after such an end repeats the last that says, so it is no transition, and the pump
/// would read as delivering until it resumed and was suspended again. It opens a suspension, unless the end counts it or a
/// later suspension than the expired one is before it. The end counts the statuses sent before the last one that gives it,
/// and, when the limit of an expiry gave it, those sent by the limit. A delivering
/// status stored before one that the end counts does not open the suspension that one reports
/// (<see cref="CountsAsync"/>).</para>
/// <para>The suspension starts at the time of the status, not at the end. No status says what the pump did between, and one
/// that says delivering can still arrive: to withhold basal the pump delivered puts insulin on board too low, the unsafe
/// direction (<see cref="PumpSuspensions.Until"/>).</para>
/// <para>While it is open, readers hold it for a day after its start, as any other. A record that ends it without saying
/// when the pump resumed counts that day from the first of the statuses in a row
/// (<see cref="PumpModeSpanClock.Transition.SuspendedSince"/>), as it would had they all arrived in order.</para>
/// <para>A person's correction holds. An end a person set is no expiry's, and none opens when a person deleted, or edited
/// and ended, a suspension that a record after the end opened, whether that record is before or after the status.</para>
/// </remarks>
internal sealed class ExpiredSuspensions(
    IPumpSnapshotRepository snapshots, IStateSpanService stateSpans, DateTime? storedBy)
{
    private readonly Dictionary<StateSpan, Expired?> _expired = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<StateSpan> _corrected = new(ReferenceEqualityComparer.Instance);

    /// <summary>The end an expiry gave a suspension.</summary>
    /// <param name="By">A record that gives the span that end.</param>
    /// <param name="CountedThrough">The end counts the statuses sent up to then.</param>
    private sealed record Expired(PumpModeSpanClock.Transition By, DateTime CountedThrough);

    /// <summary>
    /// The latest of <paramref name="spans"/> that suspended the pump and does not belong to a record sent after
    /// <paramref name="status"/>.
    /// </summary>
    public static StateSpan? LatestBefore(
        PumpModeSpanClock.Transition status, IEnumerable<StateSpan> spans, Func<StateSpan, PumpModeSpanClock.Transition?> openerOf) =>
        spans.Where(s => PumpModeLines.IsSuspension(s.State) && s.EndTimestamp != s.StartTimestamp
                && !PumpModeSpanClock.SentBefore(status, openerOf(s))
                && (openerOf(s) is not null || s.StartTimestamp <= status.At))
            .MaxBy(s => s.StartTimestamp);

    /// <summary>
    /// Whether <paramref name="latest"/>, the latest suspension before <paramref name="status"/>, still holds it, so
    /// the status can open none. While the pump is suspended every status is held, so none needs a read of its own.
    /// </summary>
    public static bool Holds(StateSpan? latest, PumpModeSpanClock.Transition status) =>
        latest is not null && (latest.EndTimestamp is not { } end || end > status.At);

    /// <summary>
    /// Adds to <paramref name="spans"/> the suspensions that can be the latest before each of <paramref name="statuses"/>.
    /// One that ended longer than two of <see cref="PumpSuspensionFold.Expiry"/> before a status is not read, and none opens.
    /// </summary>
    public async Task ReadAroundAsync(
        IReadOnlyCollection<PumpModeSpanClock.Transition> statuses, List<StateSpan> spans, CancellationToken ct)
    {
        if (statuses.Count == 0)
            return;
        var held = spans.Select(s => s.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var read = await stateSpans.GetStateSpansAroundPastClampAsync(
            StateSpanCategory.PumpMode, statuses.Min(t => t.At) - (2 * PumpSuspensionFold.Expiry), statuses.Max(t => t.At), [], 0, ct);
        spans.AddRange(read.Where(s => PumpModeLines.IsSuspension(s.State) && (s.Id is not { } id || !held.Contains(id))));
    }

    /// <summary>
    /// Whether <paramref name="status"/>, which says suspended, opens a suspension after <paramref name="latest"/>: an
    /// expiry ended that one, its end does not count the status, and no person corrected what a status after it opened.
    /// </summary>
    public async Task<bool> OpensAfterAsync(
        StateSpan latest, PumpModeSpanClock.Transition status, Func<StateSpan, PumpModeSpanClock.Transition?> openerOf,
        CancellationToken ct)
    {
        if (await ExpiredAsync(latest, openerOf, ct) is not { } expired || status.SentAt is not { } sent
            || sent <= expired.CountedThrough)
            return false;

        if (_corrected.Contains(latest))
            return false;
        var next = await snapshots.GetFirstDeliveringAfterAsync([sent], [], storedBy, ct);
        var through = next.Count > 0 ? next[0].Timestamp : DateTime.MaxValue;
        var run = (await snapshots.GetSuspendedRunAsync(through, storedBy, ct))
            .Where(p => p.At > expired.CountedThrough)
            .ToList();
        var end = latest.EndTimestamp!.Value;
        if (!await stateSpans.IsPumpSuspensionCorrectedAsync(
            [.. run.Select(p => PumpSuspensionSpanKeys.OfStatus(p.Id))], end, through,
            openSince: end, since: DateTime.UnixEpoch, ct))
            return true;
        _corrected.Add(latest);
        return false;
    }

    /// <summary>Whether an expiry ended <paramref name="latest"/> and its end counts <paramref name="status"/>.</summary>
    public async Task<bool> CountsAsync(
        StateSpan latest, PumpModeSpanClock.Transition status, Func<StateSpan, PumpModeSpanClock.Transition?> openerOf,
        CancellationToken ct) =>
        await ExpiredAsync(latest, openerOf, ct) is { } expired && status.SentAt <= expired.CountedThrough;

    /// <summary>
    /// The records that ended those of <paramref name="spans"/> that an expiry ended, one of
    /// <paramref name="resumes"/> is dated inside and that are not marked as expired.
    /// </summary>
    public async Task<IReadOnlyList<PumpModeSpanClock.Transition>> EndsAroundAsync(
        IReadOnlyCollection<PumpTransition.Resume> resumes, IEnumerable<StateSpan> spans,
        Func<StateSpan, PumpModeSpanClock.Transition?> openerOf, CancellationToken ct)
    {
        var ends = new List<PumpModeSpanClock.Transition>();
        foreach (var span in spans.Where(s => PumpModeSpanClock.EndedSuspension(s) && !s.EndedByExpiry() && resumes.Any(r => PumpSuspensionFold.IsInside(r, s))).ToList())
        {
            if (await ExpiredAsync(span, openerOf, ct) is { } expired)
                ends.Add(expired.By);
        }

        return ends;
    }

    private async Task<Expired?> ExpiredAsync(
        StateSpan span, Func<StateSpan, PumpModeSpanClock.Transition?> openerOf, CancellationToken ct)
    {
        if (!_expired.TryGetValue(span, out var expired))
            _expired[span] = expired = await ReadExpiredAsync(span, openerOf(span), ct);
        return expired;
    }

    /// <remarks>
    /// The end is the time of the first silent status after the last that said suspended, or the limit
    /// <see cref="PumpModeSpanClock.Transition.Limit"/> gives: the time of that last one, a day after the start of the
    /// suspension, or <see cref="PumpSuspensions.Confirmed"/> after a late one. All are found by their time, not as the status after another, since one stored later can lie between. The
    /// start is that of the span, or of the status that opened the one it was cut from. A pump clock further from its
    /// source's than <see cref="PumpSuspensionFold.Expiry"/> hides the status, and the end then stays. So
    /// does one that a status that says gave by a clock that is behind.
    /// </remarks>
    private async Task<Expired?> ReadExpiredAsync(StateSpan span, PumpModeSpanClock.Transition? opener, CancellationToken ct)
    {
        if (span.SupersededById is not null || span.EndTimestamp is not { } end || end <= span.StartTimestamp)
            return null;

        var limit = new PumpModeSpanClock.Transition(end, end, end);
        Expired? given = null;
        var atLimit = end == span.StartTimestamp + PumpSuspensionFold.Expiry ? new Expired(limit, end) : null;
        foreach (var snapshot in await snapshots.GetReportsAsync(
            end - (2 * PumpSuspensionFold.Expiry), end + PumpSuspensionFold.Expiry, storedBy, ct))
        {
            var transition = PumpModeFolder.TransitionOf(snapshot);
            if (snapshot.SaysSuspended() is null && transition.Ended(span, opener) && !PumpModeSpanClock.SentBefore(transition, opener))
                given = new(given?.By ?? transition, snapshot.Timestamp);
            if (snapshot.SaysSuspended() != true)
                continue;
            if (PumpModeFolder.SuspendedAt(transition) == end)
                atLimit = new(limit, snapshot.Timestamp);
            else if ((transition.At < span.StartTimestamp && transition.At + PumpSuspensionFold.Expiry == end)
                || (span.EndedByExpiry() && snapshot.Timestamp + PumpSuspensionFold.Expiry == end))
                atLimit ??= new(limit, end);
            else if (span.EndedByExpiry() && PumpModeFolder.SuspendedAt(transition) + PumpSuspensions.Confirmed == end)
                atLimit ??= new(limit, snapshot.Timestamp);
        }

        return given ?? atLimit;
    }
}
