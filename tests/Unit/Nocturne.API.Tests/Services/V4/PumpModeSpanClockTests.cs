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
