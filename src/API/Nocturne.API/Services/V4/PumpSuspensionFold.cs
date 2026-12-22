using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Models;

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
/// dated inside the cut then open. An end a person set stays.</para>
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
/// (<see cref="PumpSuspensionEnds.StartPastEnded"/>). A record that arrives after it and dates a delivery before that
/// end, or a suspend before that resume, does not take that time back.</para>
/// </remarks>
internal sealed class PumpSuspensionFold
{
    private static readonly string Suspended = PumpModeState.Suspended.ToString();
    private static readonly IReadOnlySet<PumpTransition.Suspend> NoSuspends = new HashSet<PumpTransition.Suspend>();

    private readonly SpanState _spans;
    private readonly List<StateSpan> _pumpModes;
    private readonly PumpSuspensionEnds _ends;
    private readonly Func<StateSpan, PumpModeSpanClock.Transition?> _openerOf;
    private readonly IReadOnlyList<PumpTransition> _transitions;
    private readonly IReadOnlySet<PumpTransition.Suspend> _spanDeleted;
    private readonly HashSet<StateSpan> _reopened = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<StateSpan> _endedInThisFold = new(ReferenceEqualityComparer.Instance);

    private PumpSuspensionFold(
        SpanState spans, PumpSuspensionEnds ends, Func<StateSpan, PumpModeSpanClock.Transition?> openerOf,
        IReadOnlyList<PumpTransition> transitions, IReadOnlySet<PumpTransition.Suspend> spanDeleted)
    {
        _spans = spans;
        _pumpModes = spans[StateSpanCategory.PumpMode];
        _ends = ends;
        _openerOf = openerOf;
        _transitions = transitions;
        _spanDeleted = spanDeleted;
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
    /// <see cref="IStateSpanService.GetStateSpansKeyedOrEndingAsync"/> reads, or with <paramref name="pastClamp"/>
    /// <see cref="IStateSpanService.GetStateSpansKeyedOrEndingPastClampAsync"/>.
    /// </summary>
    public static async Task ReadSpansAsync(
        IStateSpanService service, SpanState spans, IReadOnlyCollection<string> keys, IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter, CancellationToken ct, bool pastClamp = false)
    {
        var pumpModes = spans[StateSpanCategory.PumpMode];
        var held = pumpModes.Select(s => s.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var read = pastClamp
            ? await service.GetStateSpansKeyedOrEndingPastClampAsync(
                StateSpanCategory.PumpMode, keys, endingAt, firstSuspensionAfter, ct)
            : await service.GetStateSpansKeyedOrEndingAsync(
                StateSpanCategory.PumpMode, keys, endingAt, firstSuspensionAfter, ct);
        pumpModes.AddRange(read.Where(s => s.Id is not { } id || !held.Contains(id)));
    }

    /// <summary>
    /// The fold of <paramref name="transitions"/> over <paramref name="spans"/>. It reads the stored records late
    /// transitions need (<see cref="IPumpTransitionRecords"/>) when one is dated inside an ended suspension, and which
    /// suspends have a deleted span when one could end another suspension (<see cref="MayEndAnother"/>) or cover a
    /// stored suspend inside a cut.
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
        var ended = pumpModes.Where(PumpModeSpanClock.EndedSuspension).ToList();
        var inside = transitions
            .Where(t => ended.Any(s => s.StartTimestamp < t.At && s.EndTimestamp > t.At))
            .ToList();
        if (inside.Count == 0)
            return new(spans, new PumpSuspensionEnds(pumpModes, records.Resumes, records.Suspends), openerOf, transitions, spanDeleted ?? NoSuspends);

        var ends = new PumpSuspensionEnds(
            pumpModes, [.. records.Resumes, .. await records.ResumesAfterAsync(inside, ct)], records.Suspends);
        var cuts = inside.OfType<PumpTransition.Resume>()
            .SelectMany(r => ended
                .Where(s => ends.EndedByARecord(s, openerOf(s)) && PumpModeSpanClock.CutEnd(s, r.Clock, openerOf(s)) is not null)
                .Select(s => (By: r, Until: s.EndTimestamp!.Value)))
            .ToList();
        var inCuts = cuts.Count == 0
            ? SuspendsInsideCuts.None
            : await records.SuspendsInsideAsync(cuts, spanDeleted is null ? unheld : [], ct);
        return new(
            spans, ends, openerOf,
            inCuts.Reopened.Count == 0 ? transitions : [.. transitions.Concat(inCuts.Reopened).OrderBy(t => t.At)],
            spanDeleted ?? inCuts.SpanDeleted);
    }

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
                    && s.StartTimestamp < at && s.EndTimestamp > at && _ends.EndedByARecord(s, _openerOf(s))));
            folded.AddRange((resumesFirst ? together.OrderBy(t => t is PumpTransition.Suspend) : together.AsEnumerable()).Select(Fold));
        }

        return folded;
    }

    /// <summary>Folds one transition, the next in order.</summary>
    public Folded Fold(PumpTransition transition) => transition switch
    {
        PumpTransition.Suspend suspend => Fold(suspend),
        PumpTransition.Resume resume => Fold(resume),
        _ => throw new ArgumentOutOfRangeException(nameof(transition), transition.GetType(), null),
    };

    private Folded Fold(PumpTransition.Suspend suspend)
    {
        var transition = suspend.Clock;
        if (suspend.OnlyInsideACut && _ends.CarriedEnd(transition.At) is null)
            return new(suspend, []);

        // Writing a span its suspend already opened again would reopen a suspension a later resume ended.
        var keyed = KeyedTo(_pumpModes, suspend);
        if (keyed is not null && (!suspend.MayMove || _ends.EndOf(keyed) is not null))
            return new(suspend, []);

        // Judged by when it arrived, a stored suspend folded again would overtake spans stored since.
        DateTime? Overtaken(StateSpan s) =>
            suspend.OnlyInsideACut ? null : PumpModeSpanClock.OvertakenEnd(s, transition, _openerOf(s));
        var open = PumpModeSpanClock.OpenAfterRelease(_pumpModes, PumpModeLines.IsSuspension, Overtaken, _ends.EndOf);
        var overtaken = End(open, Overtaken);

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

        var span = SpanOf(
            suspend, opensAt, keyed?.OriginalId ?? PumpSuspensionSpanKeys.LookupForms(suspend.Key)[0],
            keyed is not null && suspend.KeepsStoredSource ? keyed.Source : suspend.Source);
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
            : PumpModeSpanClock.ReachedAgain(s, at, endedHere) && _ends.OpenAt(s, at);
        DateTime? Overtaken(StateSpan s) =>
            MayOvertake(s) ? PumpModeSpanClock.OvertakenEnd(s, transition, _openerOf(s)) : null;
        var ended = End(
            PumpModeSpanClock.OpenAfterRelease(
                _pumpModes, PumpModeLines.IsSuspension, Overtaken, transition.SentAt is null ? _ends.EndOf : null),
            Overtaken);

        // One ended at its own start was overtaken, not resumed.
        var resumed = ended.Any(s => s.EndTimestamp > s.StartTimestamp);

        DateTime? EndAt(StateSpan s) =>
            PumpModeLines.IsSuspension(s.State) && s.StartTimestamp <= at && _ends.OpenAt(s, at)
                && PumpModeSpanClock.ReachedAgain(s, at, endedHere)
                ? PumpModeSpanClock.EndAt(s, transition, _openerOf(s))
                : null;
        while (_pumpModes.Where(s => EndAt(s) is not null).MaxBy(s => s.StartTimestamp) is { } reached)
        {
            End(reached, EndAt(reached)!.Value);
            ended.Add(reached);
            resumed = true;
        }

        if (resumed || endedHere is not null)
            return new(resume, ended);

        // A resume dated inside a suspension a record ended says the pump was delivering from then.
        var cut = End(
            [.. _pumpModes.Where(s => PumpModeLines.IsSuspension(s.State))], s => _ends.Cut(s, transition, _openerOf(s)));
        if (cut.Count > 0)
            return new(resume, [.. ended, .. cut]);

        if (resume.Prior is not { } prior)
            return new(resume, ended, Unmatched: true);

        // The suspend before it opened no span, as when it was stored and never folded. The suspension it reports opens
        // here, unless one with an end holds the resume, or its span is stored.
        if (_ends.Holds(at) || _pumpModes.Any(s => s.OriginalId == prior.Key)
            || _ends.StartPastEnded(prior.At, prior.Clock, _openerOf) is not var (opensAt, _))
            return new(resume, ended);
        return new(resume, ended, Backfill(prior, opensAt, transition));
    }

    /// <summary>
    /// The suspension of <paramref name="prior"/>, ended by <paramref name="resume"/> or at the first stored
    /// suspension after it, whichever is sooner; none when <paramref name="resume"/> ends it at its start.
    /// </summary>
    private StateSpan? Backfill(PumpTransition.Suspend prior, DateTime opensAt, PumpModeSpanClock.Transition resume)
    {
        var span = SpanOf(prior, opensAt, prior.Key, prior.Source);
        if (PumpModeSpanClock.EndAt(span, resume, prior.Clock) is not { } end
            || StateSpanSuccessionRule.EndsNothing(nameof(StateSpanCategory.PumpMode), opensAt, end))
            return null;
        span.EndTimestamp = TimeBounds.Earlier(end, _ends.FirstStoredAfter(span));
        _spans.Open(span);
        return span;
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

    private void End(StateSpan span, DateTime end)
    {
        span.EndTimestamp = end;
        _endedInThisFold.Add(span);
        _spans.Change(span);
        _ends.Ended(span);
    }
}
