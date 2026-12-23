using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// The times a fold reads the spans around a transition (<see cref="PumpModeSpanClock.Transition.ReadAt"/>):
/// its own, and its arrival only when it was dated beyond the clock bound as it arrived. The order the source
/// sent a transition and a span's opener in decides the end, when both were sent no later than they arrived.
/// </summary>
[Trait("Category", "Unit")]
public class PumpModeSpanClockTests
{
    private static readonly DateTime Arrived = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ATransitionWithNoArrival_ReadsAtItsOwnTime()
    {
        var at = Arrived.AddDays(1);

        new PumpModeSpanClock.Transition(at, null).ReadAt.Should().Equal(at);
    }

    [Fact]
    public void ATransitionTheStoreHasNotStamped_ReadsAtItsOwnTime()
    {
        var at = Arrived.AddDays(1);

        new PumpModeSpanClock.Transition(at, default(DateTime)).ReadAt.Should().Equal(at);
    }

    [Fact]
    public void ATransitionDatedAtTheClockBound_ReadsAtItsOwnTime()
    {
        var at = AlertReadings.Bound(Arrived);

        new PumpModeSpanClock.Transition(at, Arrived).ReadAt.Should().Equal(at);
    }

    [Fact]
    public void ATransitionDatedAMillisecondBeyondTheClockBound_AlsoReadsAtItsArrival()
    {
        var at = AlertReadings.Bound(Arrived).AddMilliseconds(1);

        new PumpModeSpanClock.Transition(at, Arrived).ReadAt.Should().Equal(at, Arrived);
    }

    [Fact]
    public void ATransitionDatedAheadArrivingBelowTheMillisecond_ReadsAtItsArrivalAsTheStoreKeepsIt()
    {
        var arrived = Arrived.AddTicks(1_234_567);
        var at = Arrived.AddDays(1);

        new PumpModeSpanClock.Transition(at, arrived).ReadAt.Should().Equal(at, RecordTime.AtMillisecond(arrived));
    }

    [Fact]
    public void ATransitionThatArrivedAfterItsTime_ReadsAtItsOwnTime()
    {
        var at = Arrived.AddHours(-3);

        new PumpModeSpanClock.Transition(at, Arrived).ReadAt.Should().Equal(at);
    }

    [Fact]
    public void ATransitionSentAfterTheSpansOpener_DatedBeforeTheSpan_EndsItWhenItsSourceDatedIt()
    {
        var opener = new PumpModeSpanClock.Transition(Arrived, Arrived, Arrived);
        var sent = Arrived.AddMinutes(30).AddTicks(1_234_567);
        var transition = new PumpModeSpanClock.Transition(Arrived.AddMinutes(-30), Arrived.AddMinutes(40), sent);

        PumpModeSpanClock.EndAt(Span(Arrived, Arrived), transition, opener).Should().Be(RecordTime.AtMillisecond(sent));
        PumpModeSpanClock.EndAt(Span(Arrived, Arrived), transition).Should().BeNull();
    }

    [Fact]
    public void ATransitionSentBeforeTheSpansOpener_DatedAfterTheSpanArrived_EndsNothing()
    {
        var fast = TimeSpan.FromHours(1);
        var opener = new PumpModeSpanClock.Transition(Arrived + fast, Arrived, Arrived);
        var old = Arrived.AddMinutes(-30);
        var transition = new PumpModeSpanClock.Transition(old + fast, Arrived.AddHours(3), old);

        PumpModeSpanClock.EndAt(Span(Arrived + fast, Arrived), transition, opener).Should().BeNull();
        PumpModeSpanClock.EndAt(Span(Arrived + fast, Arrived), transition).Should().Be(Arrived + fast);
    }

    [Fact]
    public void AnOpenerSentAheadOfItsArrival_GivesNoOrder()
    {
        var ahead = Arrived.AddDays(1);
        var opener = new PumpModeSpanClock.Transition(ahead, Arrived.AddMinutes(-30), ahead);
        var transition = new PumpModeSpanClock.Transition(Arrived, Arrived.AddMinutes(30), Arrived);

        PumpModeSpanClock.EndAt(Span(ahead, Arrived.AddMinutes(-30)), transition, opener).Should().Be(ahead);
    }

    private static readonly string Suspended = PumpModeState.Suspended.ToString();

    private static readonly PumpModeSpanClock.Transition FirstOpener =
        new(Arrived, Arrived, Arrived.AddHours(-1));

    [Fact]
    public void ATransitionSentAfterTheOpenerOfASpanOfItsLine_OpensWhenThatSpanEnded()
    {
        var transition = Next(Arrived.AddMinutes(-15));

        PumpModeSpanClock.OpensAt(transition, Suspended, [Ended(Suspended)], _ => FirstOpener)
            .Should().Be(Arrived.AddMinutes(30));
    }

    [Fact]
    public void ATransitionSentBeforeTheOpenerOfASpanOfItsLine_OpensAtItsOwnTime()
    {
        var transition = Next(Arrived.AddHours(-2));

        PumpModeSpanClock.OpensAt(transition, Suspended, [Ended(Suspended)], _ => FirstOpener)
            .Should().Be(Arrived.AddHours(-2));
    }

    [Fact]
    public void ASpanOfAnotherLine_DoesNotMoveIt()
    {
        var transition = Next(Arrived.AddMinutes(-15));

        PumpModeSpanClock.OpensAt(transition, Suspended, [Ended(nameof(PumpModeState.Manual))], _ => FirstOpener)
            .Should().Be(Arrived.AddMinutes(-15));
    }

    [Fact]
    public void ALoopModeFollowingTheOtherLoopMode_OpensWhenThatSpanEnded()
    {
        var transition = Next(Arrived.AddMinutes(-15));

        PumpModeSpanClock.OpensAt(
                transition, nameof(PumpModeState.Automatic), [Ended(nameof(PumpModeState.Manual))], _ => FirstOpener)
            .Should().Be(Arrived.AddMinutes(30));
    }

    [Fact]
    public void ASpanWithNoKnownOpener_DoesNotMoveIt()
    {
        var transition = Next(Arrived.AddMinutes(-15));

        PumpModeSpanClock.OpensAt(transition, Suspended, [Ended(Suspended)], _ => null)
            .Should().Be(Arrived.AddMinutes(-15));
    }

    [Fact]
    public void ASpanEndedAfterTheTransitionArrived_DoesNotMoveIt()
    {
        var transition = new PumpModeSpanClock.Transition(
            Arrived.AddMinutes(-15), Arrived.AddMinutes(20), Arrived.AddMinutes(-15));

        PumpModeSpanClock.OpensAt(transition, Suspended, [Ended(Suspended)], _ => FirstOpener)
            .Should().Be(Arrived.AddMinutes(-15));
    }

    [Fact]
    public void ATransitionWithNoSourceTime_OpensAtItsOwnTime()
    {
        var transition = new PumpModeSpanClock.Transition(Arrived.AddMinutes(-15), Arrived.AddMinutes(45));

        PumpModeSpanClock.OpensAt(transition, Suspended, [Ended(Suspended)], _ => FirstOpener)
            .Should().Be(Arrived.AddMinutes(-15));
    }

    [Fact]
    public void ATransitionSentBeyondTheClockBoundAsItArrived_OpensAtItsOwnTime()
    {
        var arrived = Arrived.AddMinutes(45);
        var transition = new PumpModeSpanClock.Transition(
            Arrived.AddMinutes(-15), arrived, AlertReadings.Bound(arrived).AddMilliseconds(1));

        PumpModeSpanClock.OpensAt(transition, Suspended, [Ended(Suspended)], _ => FirstOpener)
            .Should().Be(Arrived.AddMinutes(-15));
    }

    [Fact]
    public void ATransitionDatedAhead_HasEndedSpansAtItsTimeAndAtItsArrival_ItsLatestStartAndEndAreThoseOfTheLatest()
    {
        var at = Arrived.AddDays(1);
        var transition = new PumpModeSpanClock.Transition(at, Arrived);
        var endedAtArrival = Span(Arrived.AddMinutes(-10), Arrived);
        endedAtArrival.EndTimestamp = Arrived;
        var endedAtItsTime = Span(Arrived.AddMinutes(-5), Arrived);
        endedAtItsTime.EndTimestamp = at;
        var open = Span(Arrived.AddMinutes(-1), Arrived);

        PumpModeSpanClock.LatestEnded([endedAtArrival, endedAtItsTime, open], PumpModeLines.IsSuspension, transition, _ => null)
            .Should().Be(new PumpModeSpanClock.AlreadyEnded(Arrived.AddMinutes(-5), at));
        PumpModeSpanClock.LatestEnded([open], PumpModeLines.IsSuspension, transition, _ => null).Should().BeNull();
    }

    /// <summary>
    /// A resume dated inside a suspension a later one ended cuts it at its own time. One dated at the start, at
    /// the end or after it, or a span still open, gives none.
    /// </summary>
    [Fact]
    public void AResumeDatedInsideAnEndedSuspension_CutsItAtItsOwnTime_AndNoneOutsideIt()
    {
        var suspension = Ended(PumpModeState.Suspended.ToString());
        PumpModeSpanClock.Transition Resume(int minutes) => new(Arrived.AddMinutes(minutes), Arrived.AddHours(2));

        PumpModeSpanClock.CutEnd(suspension, Resume(10)).Should().Be(Arrived.AddMinutes(10));
        PumpModeSpanClock.CutEnd(suspension, Resume(0)).Should().BeNull();
        PumpModeSpanClock.CutEnd(suspension, Resume(30)).Should().BeNull();
        PumpModeSpanClock.CutEnd(suspension, Resume(40)).Should().BeNull();
        PumpModeSpanClock.CutEnd(Span(Arrived, Arrived), Resume(10)).Should().BeNull();
    }

    /// <summary>
    /// A resume dated a day ahead, at the end of a suspension, is not inside it, so it does not cut it at its
    /// arrival.
    /// </summary>
    [Fact]
    public void AResumeDatedAheadAtTheEndOfASuspension_CutsNothing()
    {
        var suspension = Span(Arrived, Arrived);
        suspension.EndTimestamp = Arrived.AddDays(1);
        var resume = new PumpModeSpanClock.Transition(Arrived.AddDays(1), Arrived.AddHours(1));

        PumpModeSpanClock.CutEnd(suspension, resume).Should().BeNull();
    }

    /// <summary>
    /// A resume dated inside an ended suspension that the source sent before the suspension's opener is older,
    /// so it cuts nothing.
    /// </summary>
    [Fact]
    public void AResumeSentBeforeTheSuspensionsOpener_CutsNothing()
    {
        var suspension = Ended(PumpModeState.Suspended.ToString());
        var opener = new PumpModeSpanClock.Transition(Arrived, Arrived, Arrived);
        var resume = new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2), Arrived.AddMinutes(-5));

        PumpModeSpanClock.CutEnd(suspension, resume, opener).Should().BeNull();
    }

    /// <summary>
    /// A suspend dated inside an ended suspension, past the duplicate window from its start up to its end, is inside
    /// it whichever of the two the source sent first, and with no order at all. One at the end or before the start
    /// is not, nor one within the window of the start, which is a copy of the suspend that opened it.
    /// </summary>
    [Fact]
    public void ASuspendDatedInsideAnEndedSuspension_IsInsideItInAnyOrder()
    {
        var suspension = Ended(Suspended);
        var sentAfter = new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2), Arrived.AddHours(1));
        var sentBefore = new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2), Arrived.AddHours(-2));

        PumpModeSpanClock.Inside(suspension, Arrived.AddMinutes(10), sentAfter, FirstOpener).Should().BeTrue();
        PumpModeSpanClock.Inside(suspension, Arrived.AddMinutes(10), sentBefore, FirstOpener).Should().BeTrue();
        PumpModeSpanClock.Inside(suspension, Arrived.AddMinutes(10), sentAfter, opener: null).Should().BeTrue();
        PumpModeSpanClock.Inside(suspension, Arrived, sentAfter, opener: null).Should().BeFalse();
        PumpModeSpanClock.Inside(suspension, Arrived + DuplicateMatchingWindow.Width, sentAfter, opener: null)
            .Should().BeFalse();
        PumpModeSpanClock.Inside(suspension, Arrived + DuplicateMatchingWindow.Width + TimeSpan.FromMilliseconds(1), sentAfter, opener: null)
            .Should().BeTrue();
        PumpModeSpanClock.Inside(suspension, Arrived, sentBefore, FirstOpener).Should().BeTrue();
        PumpModeSpanClock.Inside(suspension, Arrived.AddMinutes(30), sentAfter, opener: null).Should().BeFalse();
        PumpModeSpanClock.Inside(suspension, Arrived.AddMinutes(-1), sentAfter, opener: null).Should().BeFalse();
    }

    /// <summary>
    /// An open suspension, and an ended span of a loop mode, hold only a transition sent before their opener:
    /// a later suspend opens its own suspension and the store ends the open one there, and a mode switch cuts a mode.
    /// </summary>
    [Fact]
    public void AnOpenSuspensionOrAnEndedMode_HoldsOnlyATransitionSentBeforeItsOpener()
    {
        var open = Span(Arrived, Arrived);
        var mode = Ended(nameof(PumpModeState.Automatic));
        var later = new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2), Arrived.AddHours(1));
        var earlier = new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2), Arrived.AddHours(-2));

        PumpModeSpanClock.Inside(open, Arrived.AddMinutes(10), later, FirstOpener).Should().BeFalse();
        PumpModeSpanClock.Inside(open, Arrived.AddMinutes(10), later, opener: null).Should().BeFalse();
        PumpModeSpanClock.Inside(mode, Arrived.AddMinutes(10), later, FirstOpener).Should().BeFalse();
        PumpModeSpanClock.Inside(open, Arrived.AddMinutes(10), earlier, FirstOpener).Should().BeTrue();
        PumpModeSpanClock.Inside(mode, Arrived.AddMinutes(10), earlier, FirstOpener).Should().BeTrue();
    }

    /// <summary>
    /// A record ended a suspension when the store ended it at a later one, or a resume read gave it its end. Any
    /// other end is one a person set, and a resume dated inside it cuts nothing.
    /// </summary>
    [Fact]
    public void ASuspensionEndedByARecord_IsCut_AndOneEndedByHandIsNot()
    {
        var resume = new PumpModeSpanClock.Transition(Arrived.AddMinutes(30), Arrived.AddMinutes(30));
        var late = new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2));
        var byResume = Ended(Suspended);
        var byStore = Ended(Suspended);
        byStore.SupersededById = "next";
        var byHand = Ended(Suspended);
        var ends = new PumpSuspensionEnds([byResume, byStore], [resume], []);
        var byHandOnly = new PumpSuspensionEnds([byHand], [], []);

        ends.EndedByARecord(byResume).Should().BeTrue();
        ends.EndedByARecord(byStore).Should().BeTrue();
        byHandOnly.EndedByARecord(byHand).Should().BeFalse();
        ends.Cut(byResume, late).Should().Be(Arrived.AddMinutes(10));
        ends.Cut(byStore, late).Should().Be(Arrived.AddMinutes(10));
        byHandOnly.Cut(byHand, late).Should().BeNull();
        byHandOnly.CarriedEnd(Arrived.AddMinutes(15)).Should().BeNull();
    }

    /// <summary>
    /// A suspension opened inside a cut takes the end the record gave the cut one, from the cut's start up to
    /// that end, and the earliest of overlapping cuts.
    /// </summary>
    [Fact]
    public void ASuspensionOpenedInsideACut_TakesTheEarliestEndTheRecordsGave()
    {
        var resume = new PumpModeSpanClock.Transition(Arrived.AddMinutes(30), Arrived.AddMinutes(30));
        var outer = Ended(Suspended);
        var inner = Ended(Suspended);
        inner.StartTimestamp = Arrived.AddMinutes(5);
        inner.EndTimestamp = Arrived.AddMinutes(20);
        inner.SupersededById = "next";
        var ends = new PumpSuspensionEnds([outer, inner], [resume], []);
        var late = new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2));

        ends.Cut(outer, late);
        ends.Cut(inner, late);

        ends.CarriedEnd(Arrived.AddMinutes(10)).Should().Be(Arrived.AddMinutes(20));
        ends.CarriedEnd(Arrived.AddMinutes(25)).Should().Be(Arrived.AddMinutes(30));
        ends.CarriedEnd(Arrived.AddMinutes(9)).Should().BeNull();
        ends.CarriedEnd(Arrived.AddMinutes(30)).Should().BeNull();
    }

    /// <summary>
    /// A late suspend moved past a suspension a resume ended, whose own resume is dated a day ahead. Where that resume
    /// ends what the suspend opens is measured against the suspension the suspend would open: it ends nothing that
    /// arrived after it, and it ends a suspension no earlier than its start.
    /// </summary>
    [Theory]
    [InlineData(30, 10)]
    [InlineData(65, 70)]
    public void ALateSuspend_WhoseResumeIsDatedADayAhead_OpensNothingThatResumeCannotEndAfterItsStart(int resumeArrivedMinute, int heldEndMinute)
    {
        var held = Span(Arrived, Arrived);
        held.EndTimestamp = Arrived.AddMinutes(heldEndMinute);
        var ended = new PumpModeSpanClock.Transition(Arrived.AddMinutes(heldEndMinute), Arrived.AddMinutes(heldEndMinute));
        var ahead = new PumpModeSpanClock.Transition(Arrived.AddDays(1), Arrived.AddMinutes(resumeArrivedMinute));
        var ends = new PumpSuspensionEnds([held], [ended, ahead], []);

        ends.StartPastEnded(
                Arrived.AddMinutes(5), new PumpModeSpanClock.Transition(Arrived.AddMinutes(5), Arrived.AddMinutes(60)), _ => null)
            .Should().BeNull();
    }

    /// <summary>
    /// A suspension that ends exactly where another starts was ended by a record when a status opened it, unless that
    /// other one ends nothing. A treatment's was not: its end may be one a person set.
    /// </summary>
    [Theory]
    [InlineData(PumpSuspensionSpanKeys.StatusPrefix, 60, true)]
    [InlineData(PumpSuspensionSpanKeys.StatusPrefix, 40, false)]
    [InlineData(PumpSuspensionSpanKeys.TreatmentPrefix, 60, false)]
    public void ASuspensionEndedWhereAnotherStarts_IsARecordsEnd_WhenAStatusOpenedIt(
        string prefix, int nextEndMinute, bool expected)
    {
        var span = Ended(Suspended);
        span.OriginalId = prefix + "suspend";
        span.EndTimestamp = Arrived.AddMinutes(40);
        var next = Ended(Suspended);
        next.StartTimestamp = Arrived.AddMinutes(40);
        next.EndTimestamp = Arrived.AddMinutes(nextEndMinute);

        new PumpSuspensionEnds([span, next], [], []).EndedByARecord(span).Should().Be(expected);
    }

    /// <summary>
    /// A suspension's expiry is a record's end, whoever wrote the resume that cuts it. What opens inside the cut takes that
    /// end and expired too, unless the batch says the pump was still suspended then.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASuspensionThatExpired_IsCut_AndItsEndIsKeptUnlessTheBatchSaysOtherwise(bool suspendsPastExpiry)
    {
        var expired = Ended(Suspended);
        expired.MarkExpired();
        var end = expired.EndTimestamp;
        var pumpModes = new List<StateSpan> { expired };
        var ends = new PumpSuspensionEnds(pumpModes, [], [], _ => suspendsPastExpiry);
        var late = new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2));

        ends.EndedByARecord(expired).Should().BeTrue();
        expired.EndTimestamp = ends.Cut(expired, late);
        var opened = Span(Arrived.AddMinutes(15), Arrived.AddHours(2));
        ends.Open(opened, new(opened.StartTimestamp, Arrived.AddHours(2)));

        expired.EndTimestamp.Should().Be(Arrived.AddMinutes(10));
        opened.EndTimestamp.Should().Be(suspendsPastExpiry ? null : end);
        opened.EndedByExpiry().Should().Be(!suspendsPastExpiry);
    }

    /// <summary>
    /// A suspension the fold opens ends where the store ends it, at the first suspension after it that ends
    /// something, ended by hand or by anyone: a resume after that reaches it no more. It takes a carried end only
    /// when no such suspension starts first, and the store ends the open suspensions before it at its start.
    /// </summary>
    [Fact]
    public void AnOpenedSuspension_EndsAtTheFirstSuspensionAfterIt_BeforeACarriedEnd()
    {
        var resume = new PumpModeSpanClock.Transition(Arrived.AddMinutes(60), Arrived.AddMinutes(60));
        var cutOne = Ended(Suspended);
        cutOne.EndTimestamp = Arrived.AddMinutes(60);
        var before = Span(Arrived.AddMinutes(-30), Arrived);
        var byHand = Ended(Suspended);
        byHand.StartTimestamp = Arrived.AddMinutes(40);
        byHand.EndTimestamp = Arrived.AddMinutes(50);
        var atItsStart = Span(Arrived.AddMinutes(35), Arrived);
        atItsStart.EndTimestamp = atItsStart.StartTimestamp;
        var pumpModes = new List<StateSpan> { cutOne, before, byHand, atItsStart };
        var ends = new PumpSuspensionEnds(pumpModes, [resume], []);
        ends.Cut(cutOne, new PumpModeSpanClock.Transition(Arrived.AddMinutes(10), Arrived.AddHours(2)));

        var opened = Span(Arrived.AddMinutes(20), Arrived.AddHours(2));
        ends.Open(opened, new(opened.StartTimestamp, Arrived.AddHours(2)));

        opened.EndTimestamp.Should().BeNull();
        ends.EndOf(opened).Should().Be(Arrived.AddMinutes(40));
        ends.OpenAt(opened, Arrived.AddMinutes(39)).Should().BeTrue();
        ends.OpenAt(opened, Arrived.AddMinutes(60)).Should().BeFalse();
        ends.EndOf(before).Should().Be(Arrived.AddMinutes(20));
        ends.OpenAt(byHand, Arrived.AddMinutes(45)).Should().BeFalse();

        var carried = Span(Arrived.AddMinutes(52), Arrived.AddHours(2));
        ends.Open(carried, new(carried.StartTimestamp, Arrived.AddHours(2)));

        carried.EndTimestamp.Should().Be(Arrived.AddMinutes(60));
        ends.OpenAt(carried, Arrived.AddMinutes(55)).Should().BeFalse();
    }

    /// <summary>
    /// A suspension the fold opens inside a cut ends one it opened before, which the store was to end at a later
    /// suspension, where it starts. Outside a cut that one keeps the end the store was to give it.
    /// </summary>
    [Theory]
    [InlineData(true, 20)]
    [InlineData(false, 60)]
    public void AnOpenedSuspension_EndsOneTheStoreWasToEndLater_OnlyInsideACut(bool insideACut, int firstEndMinute)
    {
        var next = Ended(Suspended);
        next.StartTimestamp = Arrived.AddMinutes(60);
        next.EndTimestamp = Arrived.AddMinutes(90);
        var cutOne = Ended(Suspended);
        cutOne.EndTimestamp = Arrived.AddMinutes(60);
        cutOne.SupersededById = "next";
        var pumpModes = new List<StateSpan> { cutOne, next };
        var ends = new PumpSuspensionEnds(pumpModes, [], []);
        if (insideACut)
        {
            cutOne.EndTimestamp = ends.Cut(
                cutOne, new PumpModeSpanClock.Transition(Arrived.AddMinutes(5), Arrived.AddHours(2)));
        }

        var first = Span(Arrived.AddMinutes(10), Arrived.AddHours(2));
        ends.Open(first, new(first.StartTimestamp, Arrived.AddHours(2)));
        pumpModes.Add(first);
        ends.EndOf(first).Should().Be(Arrived.AddMinutes(60));

        var second = Span(Arrived.AddMinutes(20), Arrived.AddHours(2));
        ends.Open(second, new(second.StartTimestamp, Arrived.AddHours(2)));

        ends.EndOf(first).Should().Be(Arrived.AddMinutes(firstEndMinute));
        ends.EndOf(second).Should().Be(Arrived.AddMinutes(60));
    }

    /// <summary>
    /// A suspension the fold ends at its own start ends nothing: the store releases a suspension it ended there,
    /// and ends one it was to end there at the next suspension after it instead.
    /// </summary>
    [Fact]
    public void ASuspensionEndedAtItsOwnStart_ReleasesWhatTheStoreEndedThere()
    {
        var next = Ended(Suspended);
        next.StartTimestamp = Arrived.AddMinutes(40);
        next.EndTimestamp = Arrived.AddMinutes(50);
        var ahead = Span(Arrived.AddMinutes(30), Arrived);
        var released = Span(Arrived.AddMinutes(-60), Arrived);
        released.EndTimestamp = ahead.StartTimestamp;
        released.SupersededById = "ahead";
        var pumpModes = new List<StateSpan> { next, ahead, released };
        var ends = new PumpSuspensionEnds(pumpModes, [], []);
        var opened = Span(Arrived.AddMinutes(20), Arrived.AddHours(2));
        ends.Open(opened, new(opened.StartTimestamp, Arrived.AddHours(2)));
        ends.EndOf(opened).Should().Be(Arrived.AddMinutes(30));

        ahead.EndTimestamp = ahead.StartTimestamp;
        ends.Ended(ahead);

        ends.EndOf(opened).Should().Be(Arrived.AddMinutes(40));
        released.EndTimestamp.Should().BeNull();
        released.SupersededById.Should().BeNull();
        ends.EndOf(ahead).Should().Be(ahead.StartTimestamp);
    }

    /// <summary>A transition the pump dated <paramref name="at"/>, sent then too, arriving 45 minutes after <see cref="Arrived"/>.</summary>
    private static PumpModeSpanClock.Transition Next(DateTime at) => new(at, Arrived.AddMinutes(45), at);

    /// <summary>A span of <paramref name="state"/> from <see cref="Arrived"/> to 30 minutes after.</summary>
    private static StateSpan Ended(string state) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = state,
        StartTimestamp = Arrived,
        EndTimestamp = Arrived.AddMinutes(30),
        CreatedAt = Arrived,
    };

    private static StateSpan Span(DateTime start, DateTime arrived) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = PumpModeState.Suspended.ToString(),
        StartTimestamp = start,
        CreatedAt = arrived,
    };
}
