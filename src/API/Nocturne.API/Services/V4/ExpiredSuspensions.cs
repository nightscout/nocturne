using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The suspensions that expired (<see cref="ReportedSuspensions"/>) before a batch arrived, told by the end they have,
/// since a span does not say what ended it. A status that arrives after such an end can contradict it.
/// </summary>
/// <remarks>
/// <para>One that says suspended repeats the last that says, so it is no transition, and without this the pump would read as
/// delivering until it resumed and was suspended again. It opens a suspension at its own time, when the end does not
/// count it and the expired suspension is still the latest one before it. It starts there and not at the end, so the time
/// between reads as delivered: a status that says delivering can still arrive for it, and to withhold basal the pump
/// delivered puts insulin on board too low (<see cref="PumpSuspensions.Until"/>). The end counts a status that was sent
/// before the one that gave it, or that an end at the limit of an expiry is not before.</para>
/// <para>A person's correction holds. An end a person set is no expiry's, and none opens when a person deleted or edited
/// one that a status after the end opened.</para>
/// </remarks>
internal sealed class ExpiredSuspensions(
    IPumpSnapshotRepository snapshots, IStateSpanService stateSpans, DateTime? storedBy)
{
    private const int Page = 500;

    private readonly Dictionary<StateSpan, Expired?> _expired = new(ReferenceEqualityComparer.Instance);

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
    /// the status can open none. While the pump is suspended every status is held, and costs no read.
    /// </summary>
    public static bool Holds(StateSpan? latest, PumpModeSpanClock.Transition status) =>
        latest is not null && (latest.EndTimestamp is not { } end || end > status.At);

    /// <summary>
    /// Adds to <paramref name="spans"/> the suspensions that can be the latest before each of <paramref name="statuses"/>.
    /// A status repeats one sent no more than <see cref="PumpSuspensionFold.Expiry"/> before it, which its suspension held.
    /// </summary>
    public async Task ReadAroundAsync(
        IReadOnlyCollection<PumpModeSpanClock.Transition> statuses, List<StateSpan> spans, CancellationToken ct)
    {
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
            || sent <= expired.CountedThrough || status.At <= latest.EndTimestamp && sent <= latest.EndTimestamp)
            return false;

        var run = (await snapshots.GetSuspendedRunAsync(sent, storedBy, ct)).Where(p => p.At > expired.CountedThrough).ToList();
        return run.Count == 0 || !await stateSpans.IsPumpSuspensionCorrectedAsync(
            [.. run.Select(p => PumpSuspensionSpanKeys.OfStatus(p.Id))], run.Min(p => p.At), sent,
            openSince: run.Min(p => p.At), since: DateTime.UnixEpoch, ct);
    }

    /// <summary>
    /// The records that ended those of <paramref name="spans"/> that an expiry ended and one of
    /// <paramref name="resumes"/> is dated inside.
    /// </summary>
    public async Task<IReadOnlyList<PumpModeSpanClock.Transition>> EndsAroundAsync(
        IReadOnlyCollection<PumpTransition.Resume> resumes, IEnumerable<StateSpan> spans,
        Func<StateSpan, PumpModeSpanClock.Transition?> openerOf, CancellationToken ct)
    {
        var ends = new List<PumpModeSpanClock.Transition>();
        foreach (var span in spans.Where(s => PumpModeSpanClock.EndedSuspension(s) && resumes.Any(r => PumpSuspensionFold.IsInside(r, s))).ToList())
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
    /// <see cref="PumpModeSpanClock.Transition.Limit"/> gives. Both are found by their time, not as the status after
    /// another, since one stored later can lie between. A pump clock further from its source's than
    /// <see cref="PumpSuspensionFold.Expiry"/> hides the status, and the end then stays.
    /// </remarks>
    private async Task<Expired?> ReadExpiredAsync(StateSpan span, PumpModeSpanClock.Transition? opener, CancellationToken ct)
    {
        if (span.SupersededById is not null || span.EndTimestamp is not { } end || end <= span.StartTimestamp)
            return null;

        var limit = new PumpModeSpanClock.Transition(end, end, end);
        Expired? atLastSuspended = null;
        var (after, through) = ((At: end - PumpSuspensionFold.Expiry, Id: Guid.Empty), end + PumpSuspensionFold.Expiry);
        while (true)
        {
            var page = await snapshots.GetPageAfterAsync(after, through, Page, storedBy, ct);
            foreach (var snapshot in page)
            {
                var transition = PumpModeFolder.TransitionOf(snapshot);
                if (snapshot.Suspended is null && transition.Ended(span, opener) && !PumpModeSpanClock.SentBefore(transition, opener))
                    return new(transition, snapshot.Timestamp);
                if (snapshot.Suspended == true && PumpModeFolder.SuspendedAt(transition) == end)
                    atLastSuspended = new(limit, snapshot.Timestamp);
            }

            if (page.Count < Page)
                break;
            after = (page[^1].Timestamp, page[^1].Id);
        }

        return atLastSuspended ?? (end == span.StartTimestamp + PumpSuspensionFold.Expiry ? new(limit, end) : null);
    }
}
