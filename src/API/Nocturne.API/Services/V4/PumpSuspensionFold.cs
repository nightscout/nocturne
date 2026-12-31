using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Folds suspends and resumes (<see cref="PumpTransition"/>) into the <see cref="StateSpanCategory.PumpMode"/> /
/// <see cref="PumpModeState.Suspended"/> spans a <see cref="SpanState"/> holds: the one fold of pump suspensions,
/// whichever records report them.
/// </summary>
/// <remarks>
/// <para>A suspend opens a span keyed to it, which the store ends at the next suspension after it and which ends every
/// open suspension before it. One dated inside a suspension that already ended starts where that one ends, or opens
/// nothing (<see cref="PumpSuspensionEnds.StartPastEnded"/>). A resume ends every open suspension it reaches, newest
/// first, at the end <see cref="PumpModeSpanClock.EndAt"/> gives; one folded before reaches only those
/// <see cref="PumpModeSpanClock.ReachedAgain"/> says. The open suspensions are read again after each end, since one
/// ended at its own start releases what the store ended there. A resume that reaches none cuts the suspension it is
/// dated inside, when a stored record gave that one its end (<see cref="PumpSuspensionEnds"/>), and the stored suspends
/// dated inside the cut then open. A resume event cuts one that a status ended too, but a status does not cut one that a
/// resume event ended (<see cref="PumpSuspensionEnds.MayBeCut"/>): the event says when the pump resumed, a status only that
/// it did. The suspended statuses past a resume event repeat the suspension it ended (<see cref="ResumedRun"/>). An end a
/// person set stays.</para>
/// <para>A suspend event sent again whose span a person deleted ends no suspension that started before it, and covers no
/// stored suspend that opens again. It still ends one dated ahead of it, at that one's own start, as any suspend that
/// arrives does. Its span still goes to the store, which refuses and counts it.</para>
/// <para>Events of one instant fold in the order they were uploaded, but inside a suspension a record already ended, or
/// what this fold cut from one, the resumes fold first, so the order of the upload does not decide what the pump did
/// after it (<see cref="FoldAll"/>).</para>
/// <para>Records of different instants give the same spans in any order of arrival and any split into uploads, whichever
/// kind they are, when none repeats the state the one before it reports. When a suspend is repeated during a suspension,
/// they give the same suspended time, which the spans may split differently: a repeated suspend event is a new
/// suspension when it is folded while the first is open, and opens nothing once that one ended, and a repeated status is
/// no transition.</para>
/// <para>One order of events gives suspended time that the others do not. A suspend event folded inside a suspension that
/// already ended runs from that end to the first resume after it that ended none, when no suspend is known between
/// (<see cref="PumpSuspensionEnds.StartPastEnded"/>), while in one upload with the rest it adds nothing past that end.
/// It keeps that time until a record contradicts it: a resume that cuts the suspension that covered it, or a suspend
/// dated in its span. The span then gives the time up (<see cref="PumpSuspensionEnds.Vacate"/>), its suspend opens
/// again at its own time when the cut leaves it uncovered, and several uploads give what one gives. Two orders still
/// differ. When the suspend dated in the span arrived before the resume that cuts, the first suspend does not open
/// again, and the time from it to the old end is not suspended. A span moved past two suspensions, one after the other,
/// keeps its time when a resume cuts one of them. A span whose start a person set keeps its time too, unless a resume
/// is dated at that start.</para>
/// <para>A late suspend event ends at the next suspension stored after it. When the stored record next after it is a
/// suspend with no span to end it, as when a person deleted that span, it ends at the first stored resume after it, if
/// that is sooner (<see cref="IPumpTransitionRecords.StoredResumeOf"/>). It stays open when its upload also sends again
/// a suspend dated between the two whose span was deleted, and the record after that one is another such suspend.</para>
/// <para>A status that repeats the state before it is no transition, but for one after a suspension that expired
/// (<see cref="ExpiredSuspensions"/>), so a suspension that a late status, or one whose
/// pump clock jumped, opens past the resumes sent after it has no resume left to end it. Once the newest two
/// statuses say delivering, the delivering statuses sent since end it (<see cref="EndContradictedAsync"/>).</para>
/// <para>A status that does not say whether the pump is suspended says nothing: it opens and ends no suspension, and
/// each status is compared with the newest before it that says, whichever device sent either.</para>
/// <para>A suspension no status confirmed for longer than <see cref="Expiry"/> has expired
/// (<see cref="ReportedSuspensions"/>): nobody knows when the pump resumed. The first status after that ends it, whatever
/// it says, at the first status after the last that said suspended or sooner (<see cref="PumpModeSpanClock"/>). One that
/// says suspended then opens a new suspension, and one that says delivering ends only what another kind of record
/// opened since. A suspension that statuses confirmed with no such gap keeps its length. A status with no pump part is not
/// stored and does not count.</para>
/// <para>A status that says delivering ends the suspension at its own time when the last that said suspended is no older
/// than <see cref="PumpSuspensions.Confirmed"/>. After a longer gap nobody knows when the pump resumed either, so it ends the suspension no
/// later than an expiry would, the end counts as one, and readers end it at a delivery in it: the status withholds
/// no basal that counted before it arrived, but for the time up to the last status that said suspended. Suspended at 0
/// and 20 and delivering at 44 hours gives 0 to 24. Past the end of a suspension that ended already it opens
/// nothing.</para>
/// <para>While the span is open the basal pill, insulin on board and <c>pump_suspended</c> read it as suspended for as long as
/// <see cref="PumpSuspensions"/> lets an open one, which a delivery ends sooner; <c>pump_suspended</c> also needs a recent
/// pump status, from any app. Once it expired they read the pump as delivering, and the time after its end as
/// delivered. Where no delivery was recorded and that end is before the one they gave the open span, that raises insulin
/// on board once, by the scheduled basal withheld between the two that still acts, and a report over that day counts
/// it. If the pump was in fact suspended for longer, insulin on board, the day's basal and its total dose are too
/// high and its suspended time too low: the direction <see cref="PumpSuspensions.Until"/> calls the safe one. A
/// delivery recorded during the suspension ends it for them, before and after it expired
/// (<see cref="PumpSuspensions.ResumedBy"/>).</para>
/// <para>A suspend event does not hide that a status's suspension before it expired: the next status that says ends that
/// one a day after its start (<see cref="EndSilentBeforeTheNext"/>).</para>
/// <para>A status that arrives after the suspension expired can still say more of it (<see cref="ExpiredSuspensions"/>):
/// one that says delivering cuts it, and one that says suspended opens a new suspension, unless the end counts it. The
/// time before that status stays unsuspended, so suspended statuses that arrive one by one can leave less suspended time
/// than they do in order: suspended at 0, delivering at 72, then suspended at 20, 40 and 60 hours gives 0 to 24 and a
/// quarter of an hour from 40 and from 60.</para>
/// </remarks>
internal sealed class PumpSuspensionFold
{
    /// <summary>How long a suspension holds with no status that confirms it: as long as an open one is read.</summary>
    public static readonly TimeSpan Expiry = TempBasal.MaxDuration;

    /// <summary>
    /// How old the last status that said suspended may be for one that says delivering to tell when the pump resumed.
    /// </summary>
    /// <remarks>
    /// A loop sends a pump status every five minutes, so one can be lost and the next can come late. A longer limit would
    /// withhold more basal that nobody knows was not delivered, up to its length. With an app that sends less often, readers
    /// end a suspension at the first delivery in it, which can be hours too early: the direction
    /// <see cref="PumpSuspensions.Until"/> calls the safe one.
    /// </remarks>
    public static readonly TimeSpan Confirmed = TimeSpan.FromMinutes(15);

    private static readonly string Suspended = PumpModeState.Suspended.ToString();
    private static readonly IReadOnlySet<PumpTransition.Suspend> NoSuspends = new HashSet<PumpTransition.Suspend>();

    private readonly SpanState _spans;
    private readonly List<StateSpan> _pumpModes;
    private readonly PumpSuspensionEnds _ends;
    private readonly Func<StateSpan, PumpModeSpanClock.Transition?> _openerOf;
    private readonly IReadOnlyList<PumpTransition> _transitions;
    private readonly IReadOnlySet<PumpTransition.Suspend> _spanDeleted;
    private readonly IReadOnlySet<PumpTransition.Resume> _priorCorrected;
    private readonly Func<PumpTransition.Suspend, PumpModeSpanClock.Transition?> _storedResumeOf;
    private readonly IReadOnlyCollection<ResumedRun> _resumedRuns;
    private readonly IReadOnlySet<StateSpan> _repeated;
    private readonly HashSet<StateSpan> _moved;
    private readonly HashSet<StateSpan> _vacated = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<StateSpan> _reopened = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<StateSpan> _endedInThisFold = new(ReferenceEqualityComparer.Instance);

    private PumpSuspensionFold(
        SpanState spans, PumpSuspensionEnds ends, Func<StateSpan, PumpModeSpanClock.Transition?> openerOf,
        IReadOnlyList<PumpTransition> transitions, IReadOnlySet<PumpTransition.Suspend> spanDeleted,
        IReadOnlySet<PumpTransition.Resume> priorCorrected,
        IPumpTransitionRecords records, IEnumerable<StateSpan> moved)
    {
        _spans = spans;
        _pumpModes = spans[StateSpanCategory.PumpMode];
        _ends = ends;
        _openerOf = openerOf;
        _transitions = transitions;
        _spanDeleted = spanDeleted;
        _priorCorrected = priorCorrected;
        _storedResumeOf = records.StoredResumeOf;
        _resumedRuns = records.ResumedRuns;
        _repeated = records.Repeated;
        _moved = new(moved, ReferenceEqualityComparer.Instance);
    }

    /// <summary>What a transition did to the spans.</summary>
    /// <param name="By">The transition.</param>
    /// <param name="Ended">The spans it ended.</param>
    /// <param name="Opened">The span it opened, if any.</param>
    /// <param name="Unmatched">Whether it is a resume that found no suspension to end and none to open.</param>
    public sealed record Folded(
        PumpTransition By, IReadOnlyList<StateSpan> Ended, StateSpan? Opened = null, bool Unmatched = false);

    /// <summary>
    /// Adds to <paramref name="spans"/> the stored pump-mode spans it does not hold yet that
    /// <see cref="IStateSpanService.GetStateSpansKeyedOrEndingPastClampAsync"/> reads: a fold that could not see a span
    /// the caller's history clamp hides would open again a suspension that ended, or open a second one for it.
    /// </summary>
    public static async Task ReadSpansAsync(
        IStateSpanService service, SpanState spans, IReadOnlyCollection<string> keys, IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter, CancellationToken ct)
    {
        var pumpModes = spans[StateSpanCategory.PumpMode];
        var held = pumpModes.Select(s => s.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var read = await service.GetStateSpansKeyedOrEndingPastClampAsync(
            StateSpanCategory.PumpMode, keys, endingAt, firstSuspensionAfter, ct);
        pumpModes.AddRange(read.Where(s => s.Id is not { } id || !held.Contains(id)));
    }

    /// <summary>
    /// The fold of <paramref name="transitions"/> over <paramref name="spans"/>. It reads the stored records late
    /// transitions need (<see cref="IPumpTransitionRecords"/>) when one is dated inside an ended suspension, and which
    /// suspends have a deleted span when one could end another suspension (<see cref="MayEndAnother"/>), is dated in a
    /// moved one (<see cref="Vacate"/>), or could cover a stored suspend inside a cut. It asks which spans were moved past the suspension that covered their suspend when a
    /// suspend with no span is dated inside an ended suspension, or a cut one ended where another starts, and only of
    /// spans that start at a resume.
    /// </summary>
    /// <param name="spans">The spans read around the transitions.</param>
    /// <param name="transitions">The transitions, in the order they fold.</param>
    /// <param name="records">The stored records around them.</param>
    /// <param name="openerOf">The transition that opened a span, when the records say when it was sent.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<PumpSuspensionFold> OpenAsync(
        SpanState spans, IReadOnlyList<PumpTransition> transitions, IPumpTransitionRecords records,
        Func<StateSpan, PumpModeSpanClock.Transition?> openerOf, CancellationToken ct)
    {
        var pumpModes = spans[StateSpanCategory.PumpMode];
        var unheld = transitions.OfType<PumpTransition.Suspend>().Where(s => KeyedTo(pumpModes, s) is null).ToList();
        var spanDeleted = MayEndAnother(pumpModes, unheld) ? await records.WithDeletedSpanAsync(unheld, ct) : null;
        var repeating = transitions.OfType<PumpTransition.Resume>()
            .Where(r => r.Prior is { } prior && KeyedTo(pumpModes, prior) is null)
            .ToList();
        var priorCorrected = repeating.Count == 0
            ? new HashSet<PumpTransition.Resume>()
            : await records.WithCorrectedPriorAsync(repeating, ct);
        var ended = pumpModes.Where(PumpModeSpanClock.EndedSuspension).ToList();
        var inside = transitions
            .Where(t => ended.Any(s => IsInside(t, s)))
            .ToList();
        if (inside.Count == 0)
            return new(
                spans, new PumpSuspensionEnds(pumpModes, records.Resumes, records.Suspends, records.EndedByAStatus), openerOf, transitions,
                spanDeleted ?? NoSuspends, priorCorrected, records, []);

        var startingAtAnEnd = ended
            .Where(s => s.EndTimestamp > s.StartTimestamp && ended.Any(e => e.StartTimestamp < s.StartTimestamp
                && e.EndTimestamp == s.StartTimestamp && inside.Any(t => IsInside(t, e))))
            .ToList();
        var around = ended.Where(s => unheld.Any(t => IsInside(t, s))).ToList();
        IReadOnlyCollection<PumpModeSpanClock.Transition> resumes =
        [
            .. records.Resumes,
            .. await records.ResumesAfterAsync(
                inside,
                [
                    .. startingAtAnEnd.Select(s => s.StartTimestamp),
                    .. startingAtAnEnd.Concat(around).Select(s => s.StartTimestamp.AddMilliseconds(-1)),
                ],
                ct),
        ];

        // A person who sets a start also leaves a span that starts later than its suspend. The fold moves one to where a resume ended the suspension around that suspend. One it moved to where
        // a resume dated ahead arrived has no such resume, and keeps its time.
        bool StartsAtAResume(StateSpan s) => resumes.Any(r => r.At == s.StartTimestamp);
        var ends = new PumpSuspensionEnds(pumpModes, resumes, records.Suspends, records.EndedByAStatus);
        var cuts = inside.OfType<PumpTransition.Resume>()
            .SelectMany(r => ended
                .Where(s => ends.MayBeCut(s, openerOf(s)) && PumpModeSpanClock.CutEnd(s, r.Clock, openerOf(s)) is not null)
                .Select(s => new PumpSuspensionCut(r, s)))
            .ToList();
        var inCuts = cuts.Count == 0
            ? SuspendsInsideCuts.None
            : await records.SuspendsInsideAsync(
                cuts, [.. startingAtAnEnd.Where(s => StartsAtAResume(s) && cuts.Any(c => c.Until == s.StartTimestamp))],
                spanDeleted is null ? unheld : [], ct);
        var mayBeMoved = around.Where(StartsAtAResume).ToList();
        List<StateSpan> moved = [.. inCuts.Moved, .. mayBeMoved.Count == 0 ? [] : await records.MovedAsync(mayBeMoved, ct)];
        // A moved span gives its time up to a suspend dated in it, unless that one's own span was deleted (Vacate).
        if (spanDeleted is null && unheld.Any(t => moved.Any(s => IsInside(t, s))))
            spanDeleted = await records.WithDeletedSpanAsync(unheld, ct);
        return new(
            spans, ends, openerOf,
            inCuts.Reopened.Count == 0 ? transitions : [.. transitions.Concat(inCuts.Reopened).OrderBy(t => t.At)],
            spanDeleted ?? inCuts.SpanDeleted, priorCorrected, records, moved);
    }

    public static bool IsInside(PumpTransition transition, StateSpan span) =>
        span.StartTimestamp < transition.At && span.EndTimestamp > transition.At;

    /// <summary>
    /// Whether one of <paramref name="unheld"/>, the suspends with no span among <paramref name="pumpModes"/>, can end
    /// another suspension: one that is open, or one of another such suspend. A suspend that arrives while the pump
    /// delivers cannot, so it costs no read.
    /// </summary>
    private static bool MayEndAnother(List<StateSpan> pumpModes, List<PumpTransition.Suspend> unheld) =>
        unheld.Count > 0
        && (unheld.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count() > 1
            || pumpModes.Any(s => PumpModeLines.IsSuspension(s.State) && s.EndTimestamp is null));

    private static StateSpan? KeyedTo(List<StateSpan> pumpModes, PumpTransition.Suspend suspend)
    {
        var forms = PumpSuspensionSpanKeys.LookupForms(suspend.Key);
        return pumpModes.FirstOrDefault(s => s.OriginalId is { } held && forms.Contains(held));
    }

    /// <summary>
    /// Folds every transition, with the stored suspends that open again. Of those at one instant inside a suspension a
    /// record already ended, or a cut of one, the resumes fold first, unless that end is dated ahead of the latest of
    /// their arrivals (<see cref="AlertReadings.AheadOfArrival"/>): it has not happened, so the suspension is still open.
    /// For events, whose order at one instant is only the upload's.
    /// </summary>
    public IReadOnlyList<Folded> FoldAll()
    {
        var folded = new List<Folded>(_transitions.Count);
        for (var i = 0; i < _transitions.Count;)
        {
            var at = _transitions[i].At;
            var together = _transitions.Skip(i).TakeWhile(t => t.At == at).ToList();
            i += together.Count;
            var arrived = together.Max(t => t.Clock.ArrivedAt);
            bool HasHappened(DateTime? end) =>
                end is { } known && !(arrived is { } latest && AlertReadings.AheadOfArrival(known, latest));
            var resumesFirst = together.Count > 1 && (HasHappened(_ends.CarriedEnd(at))
                || _pumpModes.Any(s => PumpModeSpanClock.EndedSuspension(s) && HasHappened(s.EndTimestamp)
                    && s.StartTimestamp < at && s.EndTimestamp > at && _ends.MayBeCut(s, _openerOf(s))));
            folded.AddRange((resumesFirst ? together.OrderBy(t => t is PumpTransition.Suspend) : together.AsEnumerable()).Select(Fold));
        }

        return folded;
    }

    /// <summary>Folds one transition, the next in order.</summary>
    public Folded Fold(PumpTransition transition)
    {
        var folded = transition switch
        {
            PumpTransition.Suspend suspend => Fold(suspend),
            PumpTransition.Resume resume => Fold(resume),
            _ => throw new ArgumentOutOfRangeException(nameof(transition), transition.GetType(), null),
        };
        if (transition is PumpTransition.Resume { Clock.SuspendedAt: not null })
        {
            foreach (var span in folded.Ended.Append(folded.Opened).OfType<StateSpan>().Where(s => s.EndTimestamp > s.StartTimestamp))
                span.MarkExpired();
        }

        return folded;
    }

    private Folded Fold(PumpTransition.Suspend suspend)
    {
        var transition = suspend.Clock;
        if ((suspend.OnlyInsideACut && _ends.CarriedEnd(transition.At) is null) || _resumedRuns.Any(r => r.Repeats(suspend)))
            return new(suspend, []);
        if (suspend.AfterExpiry is { } expired
            && ExpiredSuspensions.LatestBefore(transition, _pumpModes, _openerOf)?.EndTimestamp != expired)
            return new(suspend, []);

        // Writing a span its suspend already opened again would reopen a suspension a later resume ended.
        var keyed = KeyedTo(_pumpModes, suspend);
        var vacated = keyed is not null && (_vacated.Contains(keyed) || _repeated.Contains(keyed));
        if (keyed is not null && !vacated && (!suspend.MayMove || _ends.EndOf(keyed) is not null))
            return new(suspend, []);

        List<StateSpan> givenUp = keyed is null && !suspend.OnlyInsideACut && !_spanDeleted.Contains(suspend)
            ? Vacate(s => IsInside(suspend, s))
            : [];

        // Judged by when it arrived, a stored suspend folded again would overtake spans stored since.
        DateTime? Overtaken(StateSpan s) =>
            suspend.OnlyInsideACut ? null : PumpModeSpanClock.OvertakenEnd(s, transition, _openerOf(s));
        var open = PumpModeSpanClock.OpenAfterRelease(_pumpModes, PumpModeLines.IsSuspension, Overtaken, _ends.EndOf);
        List<StateSpan> overtaken = [.. givenUp, .. End(open, Overtaken)];

        // The span a stored suspend opened inside the cut covers it. Moved to that span's end, it would read a later
        // resume as its own.
        if (_reopened.Any(s => PumpModeSpanClock.Inside(s, transition.At, transition, _openerOf(s))))
            return new(suspend, overtaken);

        var insideACut = suspend.OnlyInsideACut || (suspend.FoldedAgain && _ends.CoveredByACut(transition));
        var start = PumpModeSpanClock.OpensAt(transition, Suspended, _pumpModes, _openerOf);
        if (insideACut && _ends.CarriedEnd(start) is null)
            start = transition.At;
        if (_ends.StartPastEnded(start, transition, _openerOf) is not var (opensAt, resume))
            return new(suspend, overtaken);

        // Moved past the cut, it would read a later resume as its own, or stay open with none after it.
        if (insideACut && _ends.CarriedEnd(opensAt) is null)
            return new(suspend, overtaken);

        // An open suspension this one was sent before is a newer one: when this one is dated before it, it opens its own
        // span, which the record after it ends, or the store at that suspension. A span opened inside a cut is closed, so
        // it cannot leave the pump reading as suspended.
        bool Covers(StateSpan s) =>
            !PumpModeSpanClock.SentBefore(transition, _openerOf(s))
            || PumpModeSpanClock.Inside(s, opensAt, transition, _openerOf(s));
        if (suspend.RepeatsAState && _ends.CarriedEnd(opensAt) is null && open.Except(overtaken).Any(Covers))
            return new(suspend, overtaken);

        // Paired snapshots of one suspend share a sent time with different pump clocks (Trio), so the second reads the
        // pump as delivering before it. The span its pair opened covers it, whichever of the pair is folded again.
        if (_pumpModes.Any(s => PumpModeLines.IsSuspension(s.State) && s.EndTimestamp > s.StartTimestamp
            && PumpModeSpanClock.SentTogether(transition, _openerOf(s))))
            return new(suspend, overtaken);

        resume ??= _storedResumeOf(suspend);
        if (vacated)
        {
            (keyed!.StartTimestamp, keyed.EndTimestamp, keyed.SupersededById) = (opensAt, null, null);
            _ends.Open(keyed, transition, resume);
            _spans.Change(keyed);
            _reopened.Add(keyed);
            return new(suspend, overtaken, keyed);
        }

        // A status whose pump clock jumped can open here past a resume its source sent after it: statuses S80 R100 S30,
        // then R101 S40 (sent 20), then R51 R81, then S71 (sent 61) open one from 101. EndContradictedAsync ends it.
        // Holding a new status to the resumes sent after it lost suspensions in other histories.
        var span = SpanOf(
            suspend, opensAt, keyed?.OriginalId ?? PumpSuspensionSpanKeys.LookupForms(suspend.Key)[0],
            keyed is not null && suspend.KeepsStoredSource ? keyed.Source : suspend.Source);
        // No suspend carries metadata, so what the stored span has is what a person put there.
        span.Metadata = keyed?.Metadata;
        if (_spanDeleted.Contains(suspend))
        {
            _spans.OpenUnseen(span);
            return new(suspend, overtaken, span);
        }

        if (keyed is null)
            _ends.Open(span, transition, resume);
        _spans.Open(span);
        if (suspend.OnlyInsideACut)
            _reopened.Add(span);
        return new(suspend, overtaken, span);
    }

    private Folded Fold(PumpTransition.Resume resume)
    {
        var transition = resume.Clock;
        var at = transition.At;

        // Resumes of one upload dated ahead share the arrival they end a suspension at, so an end this fold gave there
        // does not say that this resume was folded before.
        bool MayHaveEnded(StateSpan s) => s.EndTimestamp == at || !_endedInThisFold.Contains(s);
        var endedHere = PumpModeSpanClock.LatestEnded(
            _pumpModes.Where(MayHaveEnded), PumpModeLines.IsSuspension, transition, _openerOf);

        // With no sent time a resume folded before cannot be ordered against a span stored since, so it overtakes none.
        bool MayOvertake(StateSpan s) => transition.SentAt is null
            ? endedHere is null
            : PumpModeSpanClock.ReachedAgain(s, transition, _openerOf(s), endedHere) && _ends.OpenAt(s, at);
        DateTime? Overtaken(StateSpan s) =>
            MayOvertake(s) ? PumpModeSpanClock.OvertakenEnd(s, transition, _openerOf(s)) : null;
        var ended = End(
            PumpModeSpanClock.OpenAfterRelease(
                _pumpModes, PumpModeLines.IsSuspension, Overtaken, transition.SentAt is null ? _ends.EndOf : null),
            Overtaken);

        // One ended at its own start was overtaken, not resumed.
        var resumed = ended.Any(s => s.EndTimestamp > s.StartTimestamp);

        // An expiry at the status that opens the next suspension still ends one the store ends there, at its limit.
        DateTime? EndAt(StateSpan s) =>
            PumpModeLines.IsSuspension(s.State) && s.StartTimestamp <= at && _ends.OpenAt(s, transition.Limit(s, at))
                && PumpModeSpanClock.ReachedAgain(s, transition, _openerOf(s), endedHere)
                ? PumpModeSpanClock.EndAt(s, transition, _openerOf(s))
                : null;
        var reached = EndNewestFirst(EndAt);
        ended.AddRange(reached);
        ended.AddRange(EndSilentBeforeTheNext(transition));
        // A suspended status that arrived since says that the pump was still suspended shortly before this resume.
        if (resume.Prior is not null && transition.SuspendedAt is null)
        {
            foreach (var span in _pumpModes.Where(s => PumpModeLines.IsSuspension(s.State) && s.EndedByExpiry() && transition.Ended(s, _openerOf(s))))
            {
                span.UnmarkExpired();
                _spans.Change(span);
                ended.Add(span);
            }
        }

        if (resumed || reached.Count > 0 || endedHere is not null)
            return new(resume, ended);

        // A resume dated inside a suspension a record ended says the pump was delivering from then.
        var cutAt = new HashSet<DateTime>();
        var cut = End(
            [.. _pumpModes.Where(s => PumpModeLines.IsSuspension(s.State))],
            s =>
            {
                var until = s.EndTimestamp;
                var end = _ends.Cut(s, transition, _openerOf(s));
                if (end is not null)
                    cutAt.Add(until!.Value);
                return end;
            });
        if (cut.Count > 0)
            return new(resume, [.. ended, .. cut, .. Vacate(s => cutAt.Contains(s.StartTimestamp))]);

        if (resume.Prior is not { } prior)
            return new(resume, ended, Unmatched: true);
        if (_resumedRuns.Any(r => r.Repeats(prior)))
            return new(resume, ended);

        // The suspend before it opened no span, as when it was stored and never folded. The suspension it reports opens
        // here, unless one with an end holds the resume, its span is stored, or it would start after the resume took effect.
        if (_ends.Holds(at) || _pumpModes.Any(s => s.OriginalId == prior.Key)
            || _ends.StartPastEnded(prior.At, prior.Clock, _openerOf) is not var (opensAt, _)
            || (transition.SuspendedAt is not null && (opensAt > prior.At || EndsAt(prior.At)))
            || (opensAt > prior.At && opensAt >= TimeBounds.Later(at, PumpModeSpanClock.TookEffect(transition) ?? at)))
            return new(resume, ended);
        return new(resume, ended, Backfill(prior, opensAt, transition, _priorCorrected.Contains(resume)));
    }

    /// <summary>
    /// Ends each suspension of a status that expired before a suspend of another kind of record, where the store ended it,
    /// at the limit <paramref name="resume"/> gives it: no status said between that the pump was still suspended.
    /// </summary>
    private List<StateSpan> EndSilentBeforeTheNext(PumpModeSpanClock.Transition resume) =>
        resume.SuspendedAt is not { } suspended
            ? []
            : End(
                [.. _pumpModes.Where(s => PumpModeLines.IsSuspension(s.State) && s.SupersededById is not null
                    && s.StartTimestamp <= suspended && suspended < s.EndTimestamp
                    && _openerOf(s) is { } opener && PumpModeSpanClock.SentBefore(opener, resume))],
                s => resume.Limit(s, s.EndTimestamp!.Value) is var limit && limit < s.EndTimestamp ? limit : null);

    /// <summary>
    /// Whether a suspension that started before <paramref name="at"/> ended there: its end counts the suspend of that time,
    /// as the limit of an expiry does.
    /// </summary>
    private bool EndsAt(DateTime at) =>
        _pumpModes.Any(s => PumpModeSpanClock.EndedSuspension(s) && s.StartTimestamp < at && s.EndTimestamp == at);

    /// <summary>Two statuses in a row, by when their source sent them, that both say the pump delivers.</summary>
    public readonly record struct RepeatedDelivery(PumpModeSpanClock.Transition Previous, PumpModeSpanClock.Transition Repeated)
    {
        /// <summary>The first of the run they are in, when it says when the pump resumed (<see cref="PumpSuspensions.Confirmed"/>).</summary>
        public PumpModeSpanClock.Transition? Resumed { get; init; }
    }

    /// <summary>
    /// Ends each open suspension of a status that one of <paramref name="newest"/> contradicts
    /// (<see cref="ContradictedAt"/>), at the earliest end the pairs stored since it was sent give it, and returns those.
    /// A suspension of a treatment or a person stays.
    /// </summary>
    /// <remarks>
    /// The earliest end, not the end of the first pair: a status sent before the span starts ends it when that status
    /// arrived, which a backlog makes hours late, while a status sent after it can end it sooner. A later pair ends it
    /// no sooner than that pair was sent, since a pump clock behind would date the end before any status said
    /// delivering. So the read stops at the first pair sent at or past the end found so far. For the same reason
    /// <paramref name="newest"/> decides only that a span ends, not where: its clock
    /// can have gone back. When the first of the run came long after the last suspended status, none of them says when the
    /// pump resumed, so the end is no later than an expiry's, and counts as one.
    /// </remarks>
    /// <param name="newest">The pairs of the run of delivering statuses that ends at the newest one stored.</param>
    /// <param name="sentSince">Reads the pairs sent from a time on, oldest first.</param>
    /// <param name="replacedEnd">
    /// The end of the row a rebuild replaces the span of, which stays when it is sooner, and whether that row expired
    /// there (<see cref="StateSpanMetadataExtensions.EndedByExpiry"/>), which the span then did too.
    /// </param>
    public async Task<IReadOnlyList<StateSpan>> EndContradictedAsync(
        IReadOnlyList<RepeatedDelivery> newest, Func<DateTime, IAsyncEnumerable<RepeatedDelivery>> sentSince,
        Func<StateSpan, Task<(DateTime End, bool Expired)?>> replacedEnd)
    {
        var ended = new List<StateSpan>();
        while (_pumpModes.Where(s => newest.Any(p => ContradictedAt(s, p) is not null)).MaxBy(s => s.StartTimestamp) is { } open)
        {
            DateTime? read = null;
            var expired = false;
            await foreach (var pair in sentSince(_openerOf(open)!.Value.SentAt!.Value))
            {
                if (pair.Repeated.SentAt >= read)
                    break;
                if (ContradictedAt(open, pair) is not { } at)
                    continue;
                if (read is not null && pair.Repeated.SentAt is { } sent && sent > at)
                    at = pair.Repeated.Limit(open, sent);
                if (at >= read)
                    continue;
                read = at;
                expired = pair.Repeated.SuspendedAt is not null;
            }

            // The read gives none only when another upload changed the stored statuses after the newest were read.
            if (read is null)
                (read, expired) = newest.Select(p => (End: ContradictedAt(open, p), p.Repeated.SuspendedAt is not null))
                    .Where(p => p.End is not null).MinBy(p => p.End);
            var end = read!.Value;
            if (await replacedEnd(open) is { } replaced && replaced.End >= open.StartTimestamp && replaced.End < end)
                (end, expired) = replaced;
            End(open, end);
            if (expired)
                open.MarkExpired();
            ended.Add(open);
        }

        return ended;
    }

    /// <summary>
    /// The end <paramref name="pair"/> gives <paramref name="span"/>, an open suspension keyed to a status that was sent before
    /// both: as a resume at its second status (<see cref="PumpModeSpanClock.EndAt"/>), or at the first of the run, if that
    /// one was sent after the span starts and says when the pump resumed.
    /// </summary>
    private DateTime? ContradictedAt(StateSpan span, RepeatedDelivery pair) =>
        PumpModeLines.IsSuspension(span.State) && _ends.EndOf(span) is null
            && PumpSuspensionSpanKeys.IsOfStatus(span)
            && _openerOf(span) is { } opener
            && PumpModeSpanClock.SentBefore(opener, pair.Previous) && PumpModeSpanClock.SentBefore(opener, pair.Repeated)
                ? (pair.Resumed is { } resumed && resumed.SentAt >= span.StartTimestamp ? PumpModeSpanClock.EndAt(span, resumed, opener) : null)
                    ?? PumpModeSpanClock.EndAt(span, pair.Repeated, opener)
                : null;

    /// <summary>
    /// The suspension of <paramref name="prior"/>, ended by <paramref name="resume"/>, by the resume event inside its run
    /// (<see cref="ResumedRun"/>) or at the first stored suspension after it, whichever is soonest; none when one of the
    /// resumes ends it at its start. Of a
    /// suspension a person <paramref name="corrected"/>, none is written, but the fold holds it, so it covers the
    /// suspends it would cover.
    /// </summary>
    private StateSpan? Backfill(
        PumpTransition.Suspend prior, DateTime opensAt, PumpModeSpanClock.Transition resume, bool corrected)
    {
        var span = SpanOf(prior, opensAt, prior.Key, prior.Source);
        if (PumpModeSpanClock.EndAt(span, resume, prior.Clock) is not { } end)
            return null;
        if (_resumedRuns.FirstOrDefault(r => r.Holds(prior.Key)) is { } run)
            end = opensAt < run.Resume.At ? TimeBounds.Earlier(end, PumpModeSpanClock.EndAt(span, run.Resume, prior.Clock)) : opensAt;
        if (StateSpanSuccessionRule.EndsNothing(nameof(StateSpanCategory.PumpMode), opensAt, end))
            return null;
        span.EndTimestamp = TimeBounds.Earlier(end, _ends.FirstStoredAfter(span));
        if (corrected)
        {
            _pumpModes.Add(span);
            return null;
        }

        _spans.Open(span);
        return span;
    }

    /// <summary>
    /// Ends at its own start each suspension that repeats, after a resume event, the one that event ended
    /// (<see cref="ResumedRun"/>), and returns those it changed. An end a person set stays. One that the store had ended at
    /// such a suspension, as that of a suspend event, ends with the run, if no other record ends it sooner.
    /// </summary>
    public IReadOnlyList<StateSpan> EndRepeated()
    {
        var changed = new List<StateSpan>();
        foreach (var run in _resumedRuns)
        {
            var repeated = _pumpModes.Where(s => run.Repeats(s)
                    && (_ends.EndOf(s) is null || _ends.MayBeCut(s, _openerOf(s)) || run.Delivering?.Ended(s, _openerOf(s)) == true))
                .OrderBy(s => s.StartTimestamp)
                .ToList();
            foreach (var span in repeated)
            {
                var before = _pumpModes.Where(s => s != span && PumpModeLines.IsSuspension(s.State) && s.EndTimestamp != s.StartTimestamp
                    && s.StartTimestamp < span.StartTimestamp && _ends.EndOf(s) == span.StartTimestamp).ToList();
                End(span, span.StartTimestamp);
                changed.Add(span);
                foreach (var released in before.Where(s => _ends.EndOf(s) != span.StartTimestamp))
                {
                    var last = released.StartTimestamp < run.Resume.At ? run.Resume : run.End;
                    var first = _ends.FirstResumeAfter(released.StartTimestamp);
                    if ((first is null || last?.At <= first.Value.At ? last : first) is not { } resume
                        || PumpModeSpanClock.EndAt(released, resume, _openerOf(released)) is not { } end || _ends.EndOf(released) <= end)
                        continue;
                    End(released, end);
                    if (resume.SuspendedAt is not null && end > released.StartTimestamp)
                        released.MarkExpired();
                    changed.Add(released);
                }
            }
        }

        return changed;
    }

    private static StateSpan SpanOf(PumpTransition.Suspend suspend, DateTime opensAt, string key, string? source) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = Suspended,
        StartTimestamp = opensAt,
        EndTimestamp = null,
        Source = source,
        OriginalId = key,
        CreatedAt = suspend.ArrivedAt,
    };

    /// <summary>Ends each of <paramref name="open"/> that <paramref name="endOf"/> gives an end, and returns those.</summary>
    private List<StateSpan> End(List<StateSpan> open, Func<StateSpan, DateTime?> endOf)
    {
        var ended = new List<StateSpan>();
        foreach (var span in open)
        {
            if (endOf(span) is not { } end)
                continue;
            End(span, end);
            ended.Add(span);
        }

        return ended;
    }

    /// <summary>
    /// Ends the span that starts last of those <paramref name="endOf"/> gives an end, asks again, since a span ended at
    /// its own start releases others, and returns those ended.
    /// </summary>
    private List<StateSpan> EndNewestFirst(Func<StateSpan, DateTime?> endOf)
    {
        var ended = new List<StateSpan>();
        while (_pumpModes.Where(s => endOf(s) is not null).MaxBy(s => s.StartTimestamp) is { } reached)
        {
            End(reached, endOf(reached)!.Value);
            ended.Add(reached);
        }

        return ended;
    }

    /// <summary>
    /// Ends at its own start each span <paramref name="contradicted"/> names of those that start later than their own
    /// suspend, and returns those: a record contradicts the suspension that covered that suspend, or the time after it.
    /// What is suspended in one then opens with the end it had. One no record ended keeps its time.
    /// </summary>
    private List<StateSpan> Vacate(Func<StateSpan, bool> contradicted)
    {
        var vacated = _moved
            .Where(s => contradicted(s) && s.EndTimestamp > s.StartTimestamp && _ends.EndedByARecord(s, _openerOf(s))
                && !CoversASuspendThatOpensNothing(s))
            .ToList();
        foreach (var span in vacated)
        {
            _moved.Remove(span);
            _ends.Vacate(span);
            End(span, span.StartTimestamp);
            _vacated.Add(span);
        }

        return vacated;
    }

    /// <summary>
    /// Whether a suspend dated in <paramref name="moved"/> is also dated inside a suspension that no record ended, such
    /// as one a person set the end of. That suspend opens nothing (<see cref="PumpSuspensionEnds.StartPastEnded"/>), so
    /// once <paramref name="moved"/> gave its time up, nothing would hold what is suspended past the other's end.
    /// </summary>
    private bool CoversASuspendThatOpensNothing(StateSpan moved) =>
        _transitions.OfType<PumpTransition.Suspend>().Any(t => !_spanDeleted.Contains(t) && IsInside(t, moved)
            && _pumpModes.Any(s => PumpModeSpanClock.EndedSuspension(s)
                && PumpModeSpanClock.Inside(s, t.At, t.Clock, _openerOf(s)) && !_ends.EndedByARecord(s, _openerOf(s))));

    private void End(StateSpan span, DateTime end)
    {
        span.EndTimestamp = end;
        _endedInThisFold.Add(span);
        _spans.Change(span);
        _ends.Ended(span);
    }
}
