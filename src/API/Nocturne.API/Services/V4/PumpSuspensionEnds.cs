using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Which record ends each <see cref="StateSpanCategory.PumpMode"/> suspension <see cref="PumpSuspensionFold"/>
/// holds. A stored record ends a suspension: the store, at the start of the first suspension that follows
/// it (<see cref="StateSpanSuccessionRule.Follows"/>), a resume (<see cref="PumpModeSpanClock.Transition.Ended"/>), or
/// its expiry (<see cref="StateSpanMetadataExtensions.EndedByExpiry"/>).
/// Any other end (<see cref="EndedByARecord"/>), as one a person set, is no record's, and no fold moves it, but a resume
/// event moves one that a status gave (<see cref="MayBeCut"/>). A late
/// resume dated inside a suspension a record ended cuts it at its own time (<see cref="PumpModeSpanClock.CutEnd"/>), and a suspension opened inside that
/// cut takes the end the record gave, unless the store ends it sooner, and is then ended by that record too. A resume
/// reaches only a suspension that is open at its time (<see cref="OpenAt"/>). A suspension a transition opens inside
/// one a record ended starts where that one ends (<see cref="StartPastEnded"/>).
/// </summary>
/// <remarks>
/// The store records which span ended another only when it sets the end itself, so the ends it gives the open
/// suspensions on this fold's write are held here, which the fold reads but must not write.
/// </remarks>
/// <param name="pumpModes">The pump-mode spans the fold holds.</param>
/// <param name="resumes">The stored resumes the fold read, whose ends are a record's.</param>
/// <param name="suspends">When the stored suspends the fold read, the batch's among them, are dated.</param>
/// <param name="endedByAStatus">Of a fold of events, <see cref="IPumpTransitionRecords.EndedByAStatus"/>.</param>
internal sealed class PumpSuspensionEnds(
    List<StateSpan> pumpModes, IReadOnlyCollection<PumpModeSpanClock.Transition> resumes, IReadOnlyCollection<DateTime> suspends,
    IReadOnlySet<StateSpan>? endedByAStatus = null)
{
    private static readonly string Category = nameof(StateSpanCategory.PumpMode);

    private readonly Dictionary<StateSpan, DateTime?> _storeEnds = new(ReferenceEqualityComparer.Instance);
    private readonly List<CutTime> _cuts = [];
    private readonly HashSet<StateSpan> _closedAtARecord = new(ReferenceEqualityComparer.Instance);

    /// <summary>The time a cut took from a suspension, and whether that suspension had expired at its end.</summary>
    private sealed record CutTime(DateTime From, DateTime Until, bool Expired);

    /// <summary>The end <paramref name="span"/> has once the store has written the fold's spans.</summary>
    public DateTime? EndOf(StateSpan span) => _storeEnds.TryGetValue(span, out var end) ? end : span.EndTimestamp;

    /// <summary>
    /// Whether <paramref name="span"/> is open at <paramref name="at"/>: it has no end, or the store is yet to end
    /// it, at a suspension that starts after <paramref name="at"/>.
    /// </summary>
    public bool OpenAt(StateSpan span, DateTime at) =>
        EndOf(span) is not { } end || (_storeEnds.ContainsKey(span) && end > at);

    /// <summary>Whether a stored record gave <paramref name="span"/>, opened by <paramref name="opener"/>, its end.</summary>
    /// <remarks>
    /// A status's suspension that ends exactly where another starts counts: a backfill ends there with no pointer to
    /// the other. An end a person set at exactly that time reads the same, as one at a resume's time does.
    /// </remarks>
    public bool EndedByARecord(StateSpan span, PumpModeSpanClock.Transition? opener = null) =>
        span.SupersededById is not null || _closedAtARecord.Contains(span) || span.EndedByExpiry()
        || resumes.Any(resume => resume.Ended(span, opener))
        || (PumpSuspensionSpanKeys.IsOfStatus(span)
            && pumpModes.Any(s => PumpModeLines.IsSuspension(s.State) && s.StartTimestamp == span.EndTimestamp
                && EndOf(s) != s.StartTimestamp));

    /// <summary>
    /// Whether a resume dated inside <paramref name="span"/> cuts it: a record ended it, or a status did and the resume is an
    /// event.
    /// </summary>
    public bool MayBeCut(StateSpan span, PumpModeSpanClock.Transition? opener = null) =>
        EndedByARecord(span, opener) || endedByAStatus?.Contains(span) == true;

    /// <summary>The first resume the fold read that is dated after <paramref name="at"/>, if any.</summary>
    public PumpModeSpanClock.Transition? FirstResumeAfter(DateTime at) =>
        resumes.Where(r => r.At > at).OrderBy(r => r.At).Cast<PumpModeSpanClock.Transition?>().FirstOrDefault();

    /// <summary>Whether <paramref name="at"/> falls inside a suspension that has an end.</summary>
    public bool Holds(DateTime at) => pumpModes.Any(s =>
        PumpModeLines.IsSuspension(s.State) && s.StartTimestamp < at && EndOf(s) > at);

    /// <summary>
    /// The end a resume dated inside <paramref name="span"/> gives it when it may be cut (<see cref="MayBeCut"/>), kept as
    /// the end a suspension opened inside the cut takes; none otherwise.
    /// </summary>
    public DateTime? Cut(
        StateSpan span, PumpModeSpanClock.Transition transition, PumpModeSpanClock.Transition? opener = null)
    {
        if (!MayBeCut(span, opener) || PumpModeSpanClock.CutEnd(span, transition, opener) is not { } end)
            return null;
        _cuts.Add(new(end, span.EndTimestamp!.Value, span.EndedByExpiry()));
        return end;
    }

    /// <summary>
    /// Records that <paramref name="span"/>, a suspension a record ended, no longer holds its time, so a suspension
    /// opened inside it takes the end it had, as inside a cut.
    /// </summary>
    public void Vacate(StateSpan span) =>
        _cuts.Add(new(span.StartTimestamp, span.EndTimestamp!.Value, span.EndedByExpiry()));

    /// <summary>
    /// The end a suspension opened at <paramref name="opensAt"/> inside a cut takes: the earliest end a record gave
    /// a suspension cut around it. Nothing folds that record again, and no stored status between said the pump was
    /// delivering, or the cut suspension would have ended there.
    /// </summary>
    public DateTime? CarriedEnd(DateTime opensAt) => CutAround(opensAt)?.Until;

    private CutTime? CutAround(DateTime opensAt) =>
        _cuts.Where(c => c.From <= opensAt && opensAt < c.Until).MinBy(c => c.Until);

    /// <summary>
    /// Whether <paramref name="suspend"/> is held to what this fold cut from a suspension: it is dated inside the cut,
    /// and its source sent a resume after it. One with no resume after it may still be running.
    /// </summary>
    public bool CoveredByACut(PumpModeSpanClock.Transition suspend) =>
        CarriedEnd(suspend.At) is not null
        && resumes.Any(resume => PumpModeSpanClock.SentBefore(suspend, resume));

    /// <summary>
    /// Where the suspension <paramref name="transition"/> opens at <paramref name="opensAt"/> starts, and the resume
    /// that ends it. Opening inside an ended suspension (<see cref="PumpModeSpanClock.Inside"/>), or dated inside one
    /// that ends after it took effect (<see cref="PumpModeSpanClock.TookEffect"/>), it starts at that one's end, and
    /// again while a suspension of its line holds the moved start, open or ended. It opens nothing at a suspension no
    /// record ended (<see cref="EndedByARecord"/>), whose end a person may have set, at an open one, or at the end of
    /// one the store ended when the fold does not hold the suspension that ended it, which holds that end. Moved, its
    /// resume is the first dated from its own time that ended none of the suspensions it starts past, and it opens
    /// nothing when every resume after it ended one, or a suspend is dated from the moved start to before where that
    /// resume ends it, or that resume ends nothing it would open (<see cref="PumpModeSpanClock.EndAt"/> gives no
    /// end). Nor does it open when the moved start is not before its own end: where its resume ends it (the arrival
    /// of one dated ahead of it), or the first suspension after that start. The span it lets open is ended by the
    /// next transition the fold folds, that resume, which <see cref="Open"/> also gives it, so it ends there when the
    /// fold does not fold that resume.
    /// </summary>
    /// <param name="opensAt">Where the suspension would start.</param>
    /// <param name="transition">The suspend.</param>
    /// <param name="openerOf">The transition that opened a span, when the fold knows it.</param>
    public (DateTime Start, PumpModeSpanClock.Transition? Resume)? StartPastEnded(
        DateTime opensAt, PumpModeSpanClock.Transition transition, Func<StateSpan, PumpModeSpanClock.Transition?> openerOf)
    {
        var holder = pumpModes.FirstOrDefault(s => PumpModeSpanClock.EndedSuspension(s)
            && (PumpModeSpanClock.Inside(s, opensAt, transition, openerOf(s))
                || (s.EndTimestamp > PumpModeSpanClock.TookEffect(transition)
                    && PumpModeSpanClock.Inside(s, transition.At, transition, openerOf(s)))));
        if (holder is null)
            return (opensAt, null);

        var held = new List<StateSpan>();
        var start = opensAt;
        while (holder is not null)
        {
            if (holder.EndTimestamp is not { } end || !EndedByARecord(holder, openerOf(holder)))
                return null;
            held.Add(holder);
            start = TimeBounds.Later(start, end);
            var superseded = holder.SupersededById is not null;
            holder = pumpModes.FirstOrDefault(s => PumpModeLines.IsSuspension(s.State)
                && s.StartTimestamp <= start && !(EndOf(s) <= start));
            if (holder is null && superseded)
                return null;
        }

        var own = resumes.Where(r => r.At >= opensAt && !held.Any(h => r.Ended(h, openerOf(h))))
            .OrderBy(r => r.At)
            .Cast<PumpModeSpanClock.Transition?>()
            .FirstOrDefault();
        var opening = new StateSpan
        {
            Category = StateSpanCategory.PumpMode,
            State = PumpModeState.Suspended.ToString(),
            StartTimestamp = start,
            CreatedAt = transition.ArrivedAt,
        };
        return own is { } resume && PumpModeSpanClock.EndAt(opening, resume, transition) is { } resumeEnd
            && !SuspendedBetween(start, resumeEnd)
            && TimeBounds.Earlier(resumeEnd, StoreEnd(PumpModeState.Suspended.ToString(), start)) > start
            ? (start, resume)
            : null;
    }

    private bool SuspendedBetween(DateTime from, DateTime until) =>
        suspends.Concat(pumpModes.Where(s => PumpModeLines.IsSuspension(s.State)).Select(s => s.StartTimestamp))
            .Any(at => from <= at && at < until);

    /// <summary>
    /// Records the ends the store gives when it inserts <paramref name="span"/>, a suspension the fold opens: each
    /// open suspension before it ends at its start, and it ends at the first suspension that follows it. Inside a cut,
    /// one before it that the store was to end later (<see cref="OpenAt"/>) ends at its start too. When a
    /// record's end comes sooner, or no suspension follows it, it takes that end instead: its
    /// <see cref="CarriedEnd"/>, which the record that ended the cut suspension gave it, or where
    /// <paramref name="resume"/>, its own resume, ends a span <paramref name="suspend"/> opened
    /// (<see cref="PumpModeSpanClock.EndAt"/>). When the two are the same, the store gives it.
    /// </summary>
    public void Open(
        StateSpan span, PumpModeSpanClock.Transition suspend, PumpModeSpanClock.Transition? resume = null)
    {
        var cut = CutAround(span.StartTimestamp);
        var carriedEnd = cut?.Until;
        bool EndsHere(StateSpan s) => carriedEnd is null ? EndOf(s) is null : OpenAt(s, span.StartTimestamp);
        foreach (var open in pumpModes.Where(s => PumpModeLines.IsSuspension(s.State) && s.StartTimestamp < span.StartTimestamp && EndsHere(s)).ToList())
            _storeEnds[open] = span.StartTimestamp;

        var storeEnd = StoreEnd(span.State, span.StartTimestamp);
        var resumeEnd = resume is { } own ? PumpModeSpanClock.EndAt(span, own, suspend) : null;
        if (TimeBounds.Earlier(carriedEnd, resumeEnd) is { } recordEnd && !(storeEnd <= recordEnd))
        {
            span.EndTimestamp = recordEnd;
            _closedAtARecord.Add(span);
            if (recordEnd == carriedEnd ? cut!.Expired : resume?.SuspendedAt is not null)
                span.MarkExpired();
        }
        else
        {
            _storeEnds[span] = storeEnd;
        }
    }

    /// <summary>
    /// Records that the fold ended <paramref name="span"/> where its end now is. One ended at its own start ends
    /// nothing, so the store releases what it ended there (<see cref="PumpModeSpanClock.Release"/>) and ends each at
    /// the next suspension that follows it.
    /// </summary>
    public void Ended(StateSpan span)
    {
        _storeEnds.Remove(span);
        if (span.EndTimestamp is not { } end || !StateSpanSuccessionRule.EndsNothing(Category, span.StartTimestamp, end))
            return;
        PumpModeSpanClock.Release(pumpModes, span.State, end);
        foreach (var cut in _storeEnds.Where(e => e.Value == end).Select(e => e.Key).ToList())
            _storeEnds[cut] = StoreEnd(cut.State, cut.StartTimestamp);
    }

    /// <summary>
    /// The start of the first suspension the store already holds that follows <paramref name="span"/>, if any. One the
    /// fold opened does not count: the store refuses it when a person deleted its span. Nor does a stored one the fold
    /// wrote again, which has no id; only treatments do that, and only statuses backfill.
    /// </summary>
    public DateTime? FirstStoredAfter(StateSpan span) =>
        FirstFollowing(span.State, span.StartTimestamp, pumpModes.Where(s => s.Id is not null));

    private DateTime? StoreEnd(string? state, DateTime start) => FirstFollowing(state, start, pumpModes);

    private DateTime? FirstFollowing(string? state, DateTime start, IEnumerable<StateSpan> spans) => spans
        .Where(s => StateSpanSuccessionRule.Follows(Category, state, start, Category, s.State, s.StartTimestamp, EndOf(s)))
        .MinBy(s => s.StartTimestamp)?.StartTimestamp;
}
