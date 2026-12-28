using Nocturne.API.Services.Alerts;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The rule every pump-mode fold applies between a transition and an open
/// <see cref="StateSpanCategory.PumpMode"/> span. When the fold knows the time the source dated the transition
/// and the one that opened the span, apart from the pump's time, that order decides: a transition dated first
/// is older and ends nothing, and one dated after ends the span. When the pump dates that transition before
/// the span's start, as a pump clock set back does, the transition took effect when its source dated it, no
/// later than its arrival: it ends the span then, unless the span is ahead of it, or at its arrival when its
/// source dates it no later than the span's start. The span a transition opens never starts before the end
/// of a span of its line that it follows by that order and that ended by its arrival, even when neither clock
/// dates it past that end, as when its source is behind and the pump clock was set back
/// (<see cref="OpensAt"/>). A source's time gives no order when it was dated beyond the clock
/// bound as it arrived. Otherwise the clocks decide. A record's lead is how far
/// its time is ahead of when the server stored it. A span and a transition whose leads agree within the clock
/// tolerance read one clock, however fast. Otherwise the one whose lead is larger by more than the tolerance
/// is ahead of the other, when it was also dated beyond the clock bound as it arrived
/// (<see cref="AlertReadings.AheadOfArrival"/>), which is what a pump with a wrong clock reports.
/// <see cref="EndAt"/> holds the rule.
/// </summary>
/// <remarks>
/// Both sides are judged at arrival, so a fold run again after the clock has passed a transition gives the
/// same result. A span ended at its own start stays in the history, no read of what was active sees it,
/// it blocks no span the transition opens, and the store lets it end nothing
/// (<see cref="StateSpanSuccessionRule.Follows"/>). A treatment carries only the pump's time and when it arrived, so the
/// treatment fold has no order: there an old event uploaded late looks like one of a pump clock set back or
/// of a source that lags, and the clocks decide. A source clock stepped back by less than the tolerance can
/// date a transition before the one that opened the span, so it ends nothing, the span stays open, and the
/// span the transition opens starts at its own time. A fold reads, of every state, the first
/// <see cref="FollowingRead"/> spans that start after its transitions from each source its statuses name,
/// so after a pump clock set back past more of them, a span opens at the end of the latest one read.
/// <para>A suspension that expired (<see cref="ReportedSuspensions"/>) ends at the first status after the last one that
/// said suspended, whatever it says, and no later than <see cref="PumpSuspensionFold.Expiry"/> after the span's start
/// or, when that is later, than that last status (<see cref="Transition.SuspendedAt"/>). Readers withhold basal over an open suspension
/// for that long after its start (<see cref="PumpSuspensions.Until"/>), so an expiry withholds more only over time the
/// pump did say it was suspended, all of it older than <see cref="PumpSuspensionFold.Expiry"/>. Insulin on board then
/// does not go down when a suspension expires. Where a delivery was recorded after its start, readers end it at that
/// delivery, open or expired (<see cref="PumpSuspensions.ResumedBy"/>).</para>
/// </remarks>
internal static class PumpModeSpanClock
{
    /// <summary>How many spans after its transitions a fold reads, as the spans <see cref="OpensAt"/> may follow.</summary>
    public const int FollowingRead = 10;

    private static readonly string PumpModeCategory = nameof(StateSpanCategory.PumpMode);

    /// <summary>
    /// A transition at <see cref="At"/> of a record the server stored at <see cref="ArrivedAt"/>, which its
    /// source dated <see cref="SentAt"/>, apart from the pump's time, when that is known.
    /// </summary>
    /// <remarks>
    /// All three are kept as the store keeps a record time (<see cref="RecordTime.AtMillisecond"/>): any can
    /// become a span's start or end, and a fold run again compares it with the end the store kept.
    /// </remarks>
    public readonly record struct Transition(DateTime At, DateTime? ArrivedAt, DateTime? SentAt = null)
    {
        public DateTime At { get; } = RecordTime.AtMillisecond(At);

        public DateTime? ArrivedAt { get; } = ArrivedAt is { } arrived ? RecordTime.AtMillisecond(arrived) : null;

        public DateTime? SentAt { get; } = SentAt is { } sent ? RecordTime.AtMillisecond(sent) : null;

        /// <summary>
        /// For the end of a suspension that expired, or a resume that does not say when the pump resumed
        /// (<see cref="PumpSuspensions.Confirmed"/>), the time of the last status that said suspended, which limits that
        /// end (<see cref="PumpModeSpanClock"/>). Null for any other transition.
        /// </summary>
        public DateTime? SuspendedAt { get; init; }

        /// <summary>
        /// With <see cref="SuspendedAt"/>, when the first of the statuses in a row up to that last one, none more than
        /// <see cref="PumpSuspensionFold.Expiry"/> after the one before it, said suspended. A span one of the later ones
        /// opened, as a late one does past the end of a suspension that expired, runs no longer than the first one's would, or
        /// for <see cref="PumpSuspensions.Confirmed"/> when that has passed: ended at its own start it would end nothing, and
        /// a status that arrives later still would open a suspension with no end. A suspend of another kind of record is a
        /// suspension of its own.
        /// </summary>
        public DateTime? SuspendedSince { get; init; }

        /// <summary><paramref name="end"/>, no later than an expiry lets <paramref name="span"/> run.</summary>
        public DateTime Limit(StateSpan span, DateTime end)
        {
            if (SuspendedAt is not { } suspended)
                return end;
            var limit = SuspendedSince < span.StartTimestamp && PumpSuspensionSpanKeys.IsOfStatus(span)
                ? TimeBounds.Later(SuspendedSince.Value + PumpSuspensionFold.Expiry, span.StartTimestamp + PumpSuspensions.Confirmed)
                : span.StartTimestamp + PumpSuspensionFold.Expiry;
            return TimeBounds.Earlier(end, TimeBounds.Later(limit, suspended));
        }

        /// <summary>
        /// Whether <paramref name="span"/>, opened by <paramref name="opener"/> when the fold knows it, ends where
        /// this transition ends it: at its own time or arrival, or when it took effect when the span starts after
        /// it (<see cref="OvertakenEnd"/>).
        /// </summary>
        public bool Ended(StateSpan span, Transition? opener = null) =>
            span.EndTimestamp == Limit(span, At) || (IsAhead(At, ArrivedAt) && span.EndTimestamp == ArrivedAt)
            || (span.EndTimestamp > span.StartTimestamp && span.EndTimestamp == OvertakenEnd(span, this, opener));

        /// <summary>
        /// The times a fold reads the spans around: <see cref="At"/>, and the arrival of one ahead of it, where
        /// <see cref="EndAt"/> ends a span and <see cref="Ended"/> finds that end when the fold runs again.
        /// </summary>
        public IEnumerable<DateTime> ReadAt => IsAhead(At, ArrivedAt) ? [At, ArrivedAt!.Value] : [At];

        /// <summary>
        /// The ends this transition can give a span (<see cref="EndAt"/>), which <see cref="Ended"/> looks for when
        /// the fold runs again: its time, its arrival, when it took effect, and the limits of an expiry, the one after the
        /// span's start only for a span that starts at <see cref="SuspendedAt"/>.
        /// </summary>
        public IEnumerable<DateTime> Ends =>
            new[]
                {
                    At, Stamped(ArrivedAt), TookEffect(this), SuspendedAt, SuspendedAt + PumpSuspensionFold.Expiry,
                    SuspendedSince + PumpSuspensionFold.Expiry, SuspendedAt + PumpSuspensions.Confirmed,
                }
                .OfType<DateTime>().Distinct();
    }

    /// <summary>
    /// The end <paramref name="transition"/> gives <paramref name="open"/> when the span starts after it, given
    /// the transition that opened the span when the fold knows it. Dated before that one: none. Otherwise the
    /// span's own start when the span is ahead of the transition. Otherwise, dated after that one: when the
    /// transition took effect (<see cref="TookEffect"/>), or when it arrived if the source dates it no later than
    /// the span's start, as a source clock behind does, and no earlier than the span's start. Else none, since
    /// the span belongs to a later transition.
    /// </summary>
    public static DateTime? OvertakenEnd(StateSpan open, Transition transition, Transition? opener = null)
    {
        var order = SentOrder(transition, opener);
        if (open.StartTimestamp <= transition.At || ComesBefore(transition, opener))
            return null;
        if (Judge(open, transition).SpanAhead)
            return open.StartTimestamp;
        if (order is not > 0)
            return null;
        var tookEffect = TookEffect(transition)!.Value;
        return transition.Limit(
            open, NoEarlierThanStart(open, tookEffect > open.StartTimestamp ? tookEffect : transition.ArrivedAt!.Value));
    }

    /// <summary>
    /// Where the span of <paramref name="state"/> that <paramref name="transition"/> opens starts, among
    /// <paramref name="spans"/>, the pump's, given the transition that opened each when the fold knows it. Its
    /// own time, moved later by each of the pump's spans that ended after that time: to when the transition
    /// took effect (<see cref="TookEffect"/>) for any span ended by then, and to the end of a span of its line
    /// (<see cref="PumpModeLines"/>) that it follows, ended no later than its arrival. Neither moves it when its
    /// source's time gives no order.
    /// </summary>
    public static DateTime OpensAt(
        Transition transition, string state, IEnumerable<StateSpan> spans, Func<StateSpan, Transition?> openerOf)
    {
        if (Sent(transition) is null)
            return transition.At;
        var tookEffect = TookEffect(transition)!.Value;
        var opensAt = transition.At;
        foreach (var span in spans.Where(s => s.EndTimestamp > s.StartTimestamp && s.EndTimestamp > transition.At))
        {
            var end = span.EndTimestamp!.Value;
            if (end <= tookEffect)
                opensAt = TimeBounds.Later(opensAt, tookEffect);
            if (end <= transition.ArrivedAt && PumpModeLines.OnOneLine(span.State, state) && SentOrder(transition, openerOf(span)) > 0)
                opensAt = TimeBounds.Later(opensAt, end);
        }

        return opensAt;
    }

    /// <summary>
    /// The end a transition out of <paramref name="open"/>'s mode gives it, given the transition that opened
    /// the span when the fold knows it. A span that starts after the transition takes its
    /// <see cref="OvertakenEnd"/>. A transition dated before the one that opened the span ends nothing.
    /// Otherwise:
    /// <list type="bullet">
    /// <item><description>One clock, or the span ahead of the transition: the transition.</description></item>
    /// <item><description>
    /// The transition ahead of the span: when the transition arrived, and no earlier than the span's start.
    /// The transition's own time is not when the span ended, and ending there would carry the span past the
    /// present. A transition that arrived before the span did came before it, so it ends nothing, unless its source
    /// dated it after the one that opened the span, which then arrived late.
    /// </description></item>
    /// </list>
    /// An expiry's end is limited (<see cref="Transition.Limit"/>).
    /// </summary>
    public static DateTime? EndAt(StateSpan open, Transition transition, Transition? opener = null)
    {
        if (open.StartTimestamp > transition.At)
            return OvertakenEnd(open, transition, opener);
        if (ComesBefore(transition, opener))
            return null;
        if (!Judge(open, transition).TransitionAhead)
            return transition.Limit(open, transition.At);

        if (!(SentOrder(transition, opener) > 0)
            && Stamped(open.CreatedAt) is { } spanArrived && transition.ArrivedAt < RecordTime.AtMillisecond(spanArrived))
            return null;
        return transition.Limit(open, NoEarlierThanStart(open, transition.ArrivedAt!.Value));
    }

    /// <summary>
    /// The end a transition out of <paramref name="span"/>'s mode, dated inside it, gives the span a later
    /// transition ended: <see cref="EndAt"/>, which is before the span's end, since it is no later than the
    /// transition's time, or none.
    /// </summary>
    public static DateTime? CutEnd(StateSpan span, Transition transition, Transition? opener = null) =>
        span.StartTimestamp < transition.At && span.EndTimestamp > transition.At
            ? EndAt(span, transition, opener)
            : null;

    /// <summary>Whether <paramref name="span"/> is a suspension that has ended.</summary>
    public static bool EndedSuspension(StateSpan span) =>
        span.EndTimestamp is not null && PumpModeLines.IsSuspension(span.State);

    /// <summary>
    /// Whether the span a transition opens at <paramref name="opensAt"/> would start inside <paramref name="span"/>,
    /// or at its start, when a transition its source dated after this one opened that span, or when the span is
    /// an ended suspension, whichever opened it: an older transition opens nothing inside a newer span of its
    /// line, open or ended, and no suspend opens a suspension over one that already ended. One that opens before
    /// the span starts is not inside it. Nor is a suspend dated within <see cref="DuplicateMatchingWindow.Width"/>
    /// of an ended suspension's start: it is another uploader's copy of the suspend that opened it, which opens
    /// its own span for the linker to link, so the suspension stays reported while either source keeps it.
    /// </summary>
    public static bool Inside(StateSpan span, DateTime opensAt, Transition transition, Transition? opener) =>
        (SentBefore(transition, opener)
            || (EndedSuspension(span) && opensAt - span.StartTimestamp > DuplicateMatchingWindow.Width))
        && span.StartTimestamp <= opensAt
        && (span.EndTimestamp is null || span.EndTimestamp > opensAt);

    /// <summary>
    /// Whether the source dated <paramref name="transition"/> and <paramref name="opener"/> alike, as it dates the
    /// paired snapshots of one transition.
    /// </summary>
    public static bool SentTogether(Transition transition, Transition? opener) =>
        transition.SentAt is { } sent && opener?.SentAt == sent;

    /// <summary>The latest start and the latest end among the spans a transition already ended.</summary>
    public readonly record struct AlreadyEnded(DateTime Start, DateTime End);

    /// <summary>
    /// The latest start and the latest end of the <paramref name="spans"/> on <paramref name="reads"/> that
    /// <paramref name="transition"/> already ended; null when it ended none.
    /// </summary>
    public static AlreadyEnded? LatestEnded(
        IEnumerable<StateSpan> spans, Func<string?, bool> reads, Transition transition, Func<StateSpan, Transition?> openerOf)
    {
        var ended = spans.Where(s => reads(s.State) && transition.Ended(s, openerOf(s))).ToList();
        return ended.Count == 0
            ? null
            : new AlreadyEnded(ended.Max(s => s.StartTimestamp), ended.Max(s => s.EndTimestamp!.Value));
    }

    /// <summary>
    /// Whether <paramref name="resume"/> ends <paramref name="open"/> when it was folded before and
    /// ended <paramref name="endedHere"/>; every open span when it ended none.
    /// </summary>
    /// <remarks>
    /// A resume folded before does not end the open suspensions that start after the end it gave: it ends those that
    /// start before the earlier of its own time and the latest end it gave, and those that start no later than the
    /// latest suspension it ended, so a suspension stored since at the resume's instant is not ended at its own start.
    /// One that <paramref name="opener"/> opened, which the source dated before the resume, is ended all the same: the end
    /// it gave can be that of a pump clock that is behind, or the limit of an older suspension.
    /// </remarks>
    public static bool ReachedAgain(StateSpan open, Transition resume, Transition? opener, AlreadyEnded? endedHere) =>
        endedHere is not { } ended
        || SentOrder(resume, opener) > 0
        || open.StartTimestamp < TimeBounds.Earlier(resume.At, ended.End)
        || open.StartTimestamp <= ended.Start;

    private static DateTime NoEarlierThanStart(StateSpan open, DateTime end) =>
        TimeBounds.Later(end, open.StartTimestamp);

    /// <summary>
    /// When a transition took effect, apart from the pump's time: when its source dated it, and no later than
    /// its arrival; its arrival when its source's time gives no order; none when the store has not stamped it.
    /// </summary>
    public static DateTime? TookEffect(Transition transition) =>
        Stamped(transition.ArrivedAt) is { } arrived
            ? TimeBounds.Earlier(arrived, Sent(transition))
            : null;

    /// <summary>
    /// Whether the source dated <paramref name="transition"/> before <paramref name="opener"/>, so it is the
    /// older of the two; false when either time gives no order.
    /// </summary>
    public static bool SentBefore(Transition transition, Transition? opener) => SentOrder(transition, opener) < 0;

    /// <summary>
    /// Whether the source dated <paramref name="transition"/> after <paramref name="opener"/> (positive) or
    /// before it (negative); null when either time gives no order or they are the same.
    /// </summary>
    private static int? SentOrder(Transition transition, Transition? opener) =>
        Sent(transition) is { } sent && opener is { } other && Sent(other) is { } otherSent && sent != otherSent
            ? sent.CompareTo(otherSent)
            : null;

    /// <summary>
    /// Whether <paramref name="transition"/> ends nothing <paramref name="opener"/> opened: its source dated it before,
    /// or it is the expiry of an earlier suspension at the status that opened this one.
    /// </summary>
    private static bool ComesBefore(Transition transition, Transition? opener) =>
        SentOrder(transition, opener) < 0 || (transition.SuspendedAt is not null && SentTogether(transition, opener));

    private static DateTime? Sent(Transition transition) =>
        transition.SentAt is { } sent && Stamped(transition.ArrivedAt) is { } arrived
        && !AlertReadings.AheadOfArrival(sent, arrived)
            ? sent
            : null;

    /// <summary>Which of a span and a transition is ahead of the other; neither when they read one clock.</summary>
    private readonly record struct Pair(bool SpanAhead, bool TransitionAhead);

    /// <remarks>
    /// A transition that arrived late and is dated before the span arrived is an older one, as an import or a
    /// catching-up uploader sends. It puts no span ahead of it, so a span that starts after it is left to its
    /// own, however fast that span's clock. A source that lags behind its events, as a polling connector does,
    /// sends each transition late but dated after the spans before it arrived, so it still overtakes them.
    /// </remarks>
    private static Pair Judge(StateSpan span, Transition transition)
    {
        var spanLead = Lead(span.StartTimestamp, span.CreatedAt);
        var transitionLead = Lead(transition.At, transition.ArrivedAt);
        return new(
            !IsOlder(transition, span.CreatedAt) && IsAheadOf(span.StartTimestamp, span.CreatedAt, transitionLead),
            IsAheadOf(transition.At, transition.ArrivedAt, spanLead));
    }

    /// <summary>
    /// Whether a record dated <paramref name="at"/> and stored at <paramref name="storedAt"/> was ahead as it
    /// arrived and, against a record whose lead is <paramref name="otherLead"/>, still is once that lead is
    /// taken off its time. Against a record with no known lead, it is ahead as it arrived. One the store has not
    /// stamped is not ahead.
    /// </summary>
    private static bool IsAheadOf(DateTime at, DateTime? storedAt, TimeSpan? otherLead) =>
        IsAhead(at, storedAt) && (otherLead is not { } other || AlertReadings.AheadOfArrival(at - other, storedAt!.Value));

    private static bool IsAhead(DateTime at, DateTime? storedAt) =>
        Stamped(storedAt) is { } stored && AlertReadings.AheadOfArrival(at, stored);

    private static bool IsOlder(Transition transition, DateTime? spanStoredAt) =>
        Stamped(transition.ArrivedAt) is { } arrived && AlertReadings.AheadOfArrival(arrived, transition.At)
        && Stamped(spanStoredAt) is { } spanArrived && AlertReadings.AheadOfArrival(spanArrived, transition.At);

    private static TimeSpan? Lead(DateTime at, DateTime? storedAt) => Stamped(storedAt) is { } stored ? at - stored : null;

    /// <summary>
    /// The open spans of the states <paramref name="reads"/> among <paramref name="spans"/>, with those of them
    /// released by each one <paramref name="ends"/> ends at its own start (<see cref="Release"/>), and in turn
    /// by each released one it ends there, as the store releases a chain of spans dated ahead.
    /// </summary>
    /// <param name="spans">The pump-mode spans the fold holds.</param>
    /// <param name="reads">The states read.</param>
    /// <param name="ends">The end the transition gives a span.</param>
    /// <param name="endOf">A span's end as the fold sees it, when that is not its <see cref="StateSpan.EndTimestamp"/>.</param>
    public static List<StateSpan> OpenAfterRelease(
        List<StateSpan> spans, Func<string?, bool> reads, Func<StateSpan, DateTime?> ends,
        Func<StateSpan, DateTime?>? endOf = null)
    {
        endOf ??= s => s.EndTimestamp;
        var open = spans.Where(s => reads(s.State) && endOf(s) == null).ToList();
        var releasedAt = new HashSet<(DateTime Start, PumpModeLine Line)>();
        for (var i = 0; i < open.Count; i++)
        {
            var span = open[i];
            if (StateSpanSuccessionRule.EndsNothing(PumpModeCategory, span.StartTimestamp, ends(span)) && releasedAt.Add((span.StartTimestamp, PumpModeLines.Of(span.State))))
                open.AddRange(Release(spans, span.State, span.StartTimestamp).Where(s => reads(s.State)));
        }

        return open;
    }

    /// <summary>
    /// Reopens in place, and returns, each span on the line of <paramref name="state"/> the store ended at
    /// <paramref name="start"/>, the start of a span of <paramref name="state"/> about to end there: that one
    /// then ends nothing, and the store releases what it ended (<see cref="StateSpanSuccessionRule.EndsNothing"/>).
    /// </summary>
    /// <remarks>
    /// The reopened spans are not marked changed. The store's write of the span ended at its own start is
    /// what reopens them, and a write of one left open would run the store's succession on it again. A read
    /// span names its superseder by row id, which a span with an original id does not show, so a span the
    /// store ended is told by its pointer and its end.
    /// </remarks>
    public static List<StateSpan> Release(List<StateSpan> spans, string? state, DateTime start)
    {
        var released = spans
            .Where(s => PumpModeLines.OnOneLine(s.State, state) && s.SupersededById is not null && s.EndTimestamp == start)
            .ToList();
        foreach (var span in released)
        {
            span.EndTimestamp = null;
            span.SupersededById = null;
        }

        return released;
    }

    private static DateTime? Stamped(DateTime? storedAt) => storedAt is { } stored && stored != default ? stored : null;
}
