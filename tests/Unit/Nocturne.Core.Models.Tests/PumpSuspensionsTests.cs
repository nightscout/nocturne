using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class PumpSuspensionsTests
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const long Hour = 60 * 60 * 1000;
    private static readonly long T0 = new DateTimeOffset(Start).ToUnixTimeMilliseconds();

    private static StateSpan Span(
        double fromHours, double? toHours, string state = nameof(PumpModeState.Suspended),
        StateSpanCategory category = StateSpanCategory.PumpMode, string? id = null) => new()
        {
            Id = id ?? Guid.NewGuid().ToString(),
            Category = category,
            State = state,
            StartTimestamp = Start.AddHours(fromHours),
            EndTimestamp = toHours is { } h ? Start.AddHours(h) : null,
        };

    private static List<(double From, double To)> Hours(IEnumerable<TempBasal> pieces) =>
        [.. pieces.Select(p => ((p.StartMills - T0) / (double)Hour, (p.EndMills!.Value - T0) / (double)Hour))];

    [Fact]
    public void EachSuspension_IsAZeroRateSuspendedTempBasalCarryingItsSpansId()
    {
        var id = Guid.NewGuid();

        var piece = PumpSuspensions.Of([Span(1, 2, id: id.ToString())]).Until(T0 + 24 * Hour).Single();

        (piece.Id, piece.Rate, piece.Origin).Should().Be((id, 0.0, TempBasalOrigin.Suspended));
        Hours([piece]).Should().Equal((1, 2));
    }

    [Fact]
    public void ASpanWhoseIdIsNotAGuid_KeepsItsTime_WithAnEmptyId()
    {
        var piece = PumpSuspensions.Of([Span(1, 2, id: "pump-suspended:42")]).Until(T0 + 24 * Hour).Single();

        piece.Id.Should().Be(Guid.Empty);
        Hours([piece]).Should().Equal((1, 2));
    }

    [Fact]
    public void OnlyThePumpModeSpansOnTheSuspensionLineCount()
    {
        PumpSuspensions.Of(
            [
                Span(1, 2, nameof(PumpModeState.Manual)),
                Span(1, 2, nameof(PumpModeState.Automatic)),
                Span(1, 2, category: StateSpanCategory.Override),
            ])
            .Until(T0 + 24 * Hour).Should().BeEmpty();
    }

    [Fact]
    public void TheSuspensions_ComeInStartOrder()
    {
        Hours(PumpSuspensions.Of([Span(5, 6), Span(1, 2), Span(3, 4)]).Until(T0 + 24 * Hour))
            .Should().Equal((1, 2), (3, 4), (5, 6));
    }

    [Fact]
    public void NoSuspensionRunsPastUntil_AndOneStillOpenRunsToIt()
    {
        Hours(PumpSuspensions.Of([Span(1, 5), Span(2, null)]).Until(T0 + 3 * Hour))
            .Should().Equal((1, 3), (2, 3));
    }

    [Fact]
    public void AnOpenSuspensionBegunThirtyHoursBeforeUntil_WithholdsBasalForExactlyTheLongestTempBasal()
    {
        Hours(PumpSuspensions.Of([Span(0, null)]).Until(T0 + 30 * Hour)).Should().Equal((0, 24));
    }

    [Fact]
    public void AnOpenSuspensionBegunTwoHoursBeforeUntil_RunsToUntil()
    {
        Hours(PumpSuspensions.Of([Span(28, null)]).Until(T0 + 30 * Hour)).Should().Equal((28, 30));
    }

    [Fact]
    public void AClosedSuspensionLongerThanTheLongestTempBasal_IsNotCut()
    {
        Hours(PumpSuspensions.Of([Span(0, 30)]).Until(T0 + 40 * Hour)).Should().Equal((0, 30));
    }

    [Fact]
    public void ASuspensionThatStartsAtOrAfterUntil_GivesNoPiece()
    {
        PumpSuspensions.Of([Span(3, null), Span(4, 5)]).Until(T0 + 3 * Hour).Should().BeEmpty();
    }

    private static TempBasal Temp(double atHours, double? rate, TempBasalOrigin origin = TempBasalOrigin.Algorithm) => new()
    {
        StartTimestamp = Start.AddHours(atHours),
        EndTimestamp = Start.AddHours(atHours + 0.5),
        Rate = rate,
        Origin = origin,
    };

    private static Bolus BolusAt(double atHours) => new() { Timestamp = Start.AddHours(atHours), Insulin = 1 };

    private static List<(double From, double To)> Resumed(
        StateSpan span, IEnumerable<TempBasal> temps, IEnumerable<Bolus> boluses, double untilHours = 30,
        params PumpSnapshot[] statuses) =>
        Hours(PumpSuspensions.Of([span]).ResumedBy(temps, boluses, statuses).Until(T0 + (long)(untilHours * Hour)));

    [Fact]
    public void AnOpenSuspension_EndsAtTheFirstNonZeroTempBasalAfterItsStart()
    {
        Resumed(Span(1, null), [Temp(4, 1.2), Temp(3, 0.8)], []).Should().Equal((1, 3));
    }

    [Fact]
    public void AnOpenSuspension_EndsAtTheFirstBolusAfterItsStart()
    {
        Resumed(Span(1, null), [Temp(4, 1.2)], [BolusAt(5), BolusAt(2.5)]).Should().Equal((1, 2.5));
    }

    [Fact]
    public void AStoredScheduledTempBasal_EndsAnOpenSuspension()
    {
        Resumed(Span(1, null), [Temp(2, 0.9, TempBasalOrigin.Scheduled)], []).Should().Equal((1, 2));
    }

    [Theory]
    [InlineData(0.0, TempBasalOrigin.Algorithm)]
    [InlineData(null, TempBasalOrigin.Algorithm)]
    [InlineData(1.0, TempBasalOrigin.Suspended)]
    public void ATempBasalThatDeliversNothing_DoesNotEndAnOpenSuspension(double? rate, TempBasalOrigin origin)
    {
        Resumed(Span(1, null), [Temp(2, rate, origin)], []).Should().Equal((1, 25));
    }

    [Fact]
    public void ADeliveryAtOrBeforeTheStart_DoesNotEndAnOpenSuspension()
    {
        Resumed(Span(1, null), [Temp(0.5, 1.0), Temp(1, 1.0)], [BolusAt(0.5), BolusAt(1)]).Should().Equal((1, 25));
    }

    [Fact]
    public void ADeliveryLaterThanTheLongestTempBasal_LeavesTheCapToEndIt()
    {
        Resumed(Span(1, null), [Temp(26, 1.0), Temp(25, 1.0)], [BolusAt(27)]).Should().Equal((1, 25));
    }

    [Fact]
    public void AClosedSuspension_KeepsItsEndWhateverIsDeliveredInIt()
    {
        Resumed(Span(1, 6), [Temp(2, 1.0)], [BolusAt(3)]).Should().Equal((1, 6));
    }

    private static PumpSnapshot Status(double atHours, bool? suspended) =>
        new() { Timestamp = Start.AddHours(atHours), Suspended = suspended };

    /// <summary>
    /// A bolus at hour 3 and one at hour 5, in a suspension from hour 1, and what statuses say around the first, each at a
    /// minute from it: S suspended, D delivering, U nothing.
    /// </summary>
    [Theory]
    [InlineData("S-5 S5", 5)]
    [InlineData("S-5 S10", 5)]
    [InlineData("S-15 S0 S5", 5)]
    [InlineData("S-5 U-1 U1 S5", 5)]
    [InlineData("D-30 S-5 S5 D30", 5)]
    [InlineData("", 3)]
    [InlineData("S-5", 3)]
    [InlineData("S5", 3)]
    [InlineData("S-5 S0", 3)]
    [InlineData("S-5 S11", 3)]
    [InlineData("S-11 S5", 3)]
    [InlineData("S-60 S60", 3)]
    [InlineData("S-5 D5", 3)]
    [InlineData("D-5 S5", 3)]
    [InlineData("S-5 S5 D5", 3)]
    [InlineData("S-5 D-1 D1 S5", 3)]
    [InlineData("U-5 U5", 3)]
    public void ADeliveryBetweenSuspendedStatusesCloseTogether_EndsNoSuspension(string around, double ends)
    {
        PumpSnapshot[] statuses =
        [
            .. around.Split(' ', StringSplitOptions.RemoveEmptyEntries).Reverse().Select(s => Status(
                3 + (int.Parse(s[1..]) / 60.0), s[0] switch { 'S' => true, 'D' => false, _ => null })),
        ];

        Resumed(Span(1, null), [], [BolusAt(3), BolusAt(5)], statuses: statuses).Should().Equal((1, ends));
        Resumed(Span(1, null), [Temp(3, 1.0), Temp(5, 1.0)], [], statuses: statuses).Should().Equal((1, ends));
        Resumed(Expired(1, 20), [], [BolusAt(3), BolusAt(5)], statuses: statuses).Should().Equal((1, ends));
    }

    /// <summary>
    /// Statuses around a bolus at hour 3, each at a minute from it with what its pump clock reads. An old reading sent again
    /// says nothing of the bolus. A clock that is wrong by the same time in each status is no old reading.
    /// </summary>
    [Theory]
    [InlineData("S-5@-5 S5@5", 25)]
    [InlineData("S-5@-65 S5@-55", 25)]
    [InlineData("S-5@55 S5@65", 25)]
    [InlineData("S-5@-5 S5@4", 25)]
    [InlineData("S-5@-5 S5@-5", 3)]
    [InlineData("S-5@-65 S5@-65 S10@-65", 3)]
    [InlineData("S-5@-5 S5@-2", 3)]
    [InlineData("S-5@-5 D2@-58 S5@5", 3)]
    public void AStatusThatSendsAnOldPumpReadingAgain_ContradictsNoDelivery(string around, double ends)
    {
        PumpSnapshot[] statuses =
        [
            .. around.Split(' ').Select(s =>
            {
                var times = s[1..].Split('@').Select(int.Parse).ToArray();
                var status = Status(3 + (times[0] / 60.0), s[0] == 'S');
                status.Clock = Start.AddHours(3).AddMinutes(times[1]).ToString("o");
                return status;
            }),
        ];

        Resumed(Span(1, null), [], [BolusAt(3)], statuses: statuses).Should().Equal((1, ends));
    }

    private static PumpSnapshot[] EveryFiveMinutes(double fromHours, double toHours, double clockAheadHours) =>
    [
        .. Enumerable.Range(0, (int)Math.Round((toHours - fromHours) * 12)).Select(i =>
        {
            var status = Status(fromHours + (i / 12.0), true);
            status.Clock = status.Timestamp.AddHours(clockAheadHours).ToString("o");
            return status;
        }),
    ];

    [Fact]
    public void AClockCorrectedBetweenTwoDeliveries_IsReadForEachByTheStatusesAroundIt()
    {
        PumpSnapshot[] statuses = [.. EveryFiveMinutes(1, 5, clockAheadHours: 1), .. EveryFiveMinutes(5, 7.25, clockAheadHours: 0)];

        Resumed(Span(1, null), [], [BolusAt(4.01), BolusAt(7.01)], statuses: statuses).Should().Equal((1, 25));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AnotherSuspensionInTheSameRead_WithAnotherClockError_ChangesNoEnd(double otherClockAheadHours)
    {
        PumpSnapshot[] statuses =
            [.. EveryFiveMinutes(1, 5, otherClockAheadHours), .. EveryFiveMinutes(50, 54, clockAheadHours: -1)];

        Hours(PumpSuspensions.Of([Expired(1, 20), Span(50, null)])
            .ResumedBy([], [BolusAt(3.01), BolusAt(52.01)], statuses).Until(T0 + 60 * Hour))
            .Should().Equal((1, 20), (50, 60));
    }

    /// <summary>One status with a clock an hour ahead brings none an hour away next to the bolus.</summary>
    [Fact]
    public void AStatusAnHourFromADelivery_ContradictsItWithNoClockError()
    {
        PumpSnapshot At(double minute, double clock)
        {
            var status = Status(3 + (minute / 60), true);
            status.Clock = Start.AddHours(3).AddMinutes(clock).ToString("o");
            return status;
        }

        Resumed(Span(1, null), [], [BolusAt(3)], statuses: [At(-2, -2), At(56, 56), At(61, 121), At(66, 66)])
            .Should().Equal((1, 3));
    }

    /// <summary>AAPS sends no flag, only the text of its running mode.</summary>
    [Fact]
    public void ADeliveryBetweenStatusesWhoseTextSaysSuspended_EndsNoSuspension()
    {
        PumpSnapshot Texted(double atHours, string text) => new() { Timestamp = Start.AddHours(atHours), PumpStatus = text };
        var (suspended, delivering) = (PumpSnapshotSuspension.SuspendedTexts[0], PumpSnapshotSuspension.DeliveringTexts[0]);

        Resumed(Span(1, null), [], [BolusAt(3)], statuses: [Texted(2.95, suspended), Texted(3.05, suspended)]).Should().Equal((1, 25));
        Resumed(Span(1, null), [], [BolusAt(3)], statuses: [Texted(2.95, suspended), Texted(3.05, delivering)]).Should().Equal((1, 3));
    }

    [Fact]
    public void ASuspensionWithOnlyDeliveriesTheStatusesContradict_RunsToItsCapOrItsEnd()
    {
        PumpSnapshot[] statuses = [Status(2.95, true), Status(3.05, true)];

        Resumed(Span(1, null), [], [BolusAt(3)], statuses: statuses).Should().Equal((1, 25));
        Resumed(Expired(1, 20), [], [BolusAt(3)], statuses: statuses).Should().Equal((1, 20));
    }

    [Fact]
    public void EachOpenSuspension_EndsAtTheFirstDeliveryAfterItsOwnStart()
    {
        Hours(PumpSuspensions.Of([Span(1, null), Span(4, null)]).ResumedBy([Temp(3, 1.0), Temp(5, 1.0)], [], []).Until(T0 + 30 * Hour))
            .Should().Equal((1, 3), (4, 5));
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("SuSpEnDeD")]
    public void ASuspensionStoredInAnotherCase_EndsAtTheFirstDeliveryOrAtTheCap(string state)
    {
        var span = Span(1, null, state);

        Resumed(span, [Temp(3, 1.0)], []).Should().Equal((1, 3));
        PumpSuspensions.Of([span]).ResumedBy([], [], []).EndOf(span, T0 + 30 * Hour).Should().Be(T0 + 25 * Hour);
    }

    [Fact]
    public void ResumeWindows_AreAfterEachOpenStartUntilTheCap()
    {
        PumpSuspensions.Of([Span(1, 2), Span(3, null)]).ResumeWindows
            .Should().Equal((T0 + 3 * Hour, T0 + 27 * Hour));
    }

    [Fact]
    public void EndOf_AnOpenSuspensionADeliveryEnded_IsTheDeliveryOnceItHasCome()
    {
        var span = Span(1, null);
        var suspensions = PumpSuspensions.Of([span]).ResumedBy([Temp(3, 1.0)], [], []);

        (suspensions.EndOf(span, T0 + 3 * Hour), suspensions.EndOf(span, T0 + 3 * Hour - 1))
            .Should().Be((T0 + 3 * Hour, (long?)null));
    }

    [Fact]
    public void EndOf_AnOpenSuspensionNothingEnded_IsTheCapOnceItHasPassed()
    {
        var span = Span(1, null);
        var suspensions = PumpSuspensions.Of([span]).ResumedBy([], [], []);

        (suspensions.EndOf(span, T0 + 30 * Hour), suspensions.EndOf(span, T0 + 2 * Hour))
            .Should().Be((T0 + 25 * Hour, (long?)null));
    }

    [Fact]
    public void EndOf_AClosedSpanOrAnotherMode_IsItsOwnEnd()
    {
        var closed = Span(1, 2);
        var automatic = Span(1, null, nameof(PumpModeState.Automatic));
        var suspensions = PumpSuspensions.Of([closed, automatic]).ResumedBy([Temp(1.5, 1.0)], [], []);

        (suspensions.EndOf(closed, T0 + Hour), suspensions.EndOf(automatic, T0 + 30 * Hour))
            .Should().Be((T0 + 2 * Hour, (long?)null));
    }

    [Fact]
    public void EndOf_TellsOpenSuspensionsApartByIdAndStart()
    {
        var first = Span(1, null, id: "not-a-guid");
        var second = Span(4, null, id: "not-a-guid");
        var other = Span(4, null);
        var suspensions = PumpSuspensions.Of([first, second, other]).ResumedBy([Temp(3, 1.0), Temp(5, 1.0)], [], []);

        (suspensions.EndOf(first, T0 + 30 * Hour), suspensions.EndOf(second, T0 + 30 * Hour), suspensions.EndOf(other, T0 + 30 * Hour))
            .Should().Be((T0 + 3 * Hour, T0 + 5 * Hour, T0 + 5 * Hour));
    }

    [Fact]
    public void EndOf_AnOpenSuspensionItWasNotReadFrom_IsTheCapOnceItHasPassed()
    {
        var unread = Span(1, null);
        var read = PumpSuspensions.Of([Span(30, null)]);

        (PumpSuspensions.None.EndOf(unread, T0 + 2 * Hour), PumpSuspensions.None.EndOf(unread, T0 + 25 * Hour - 1), PumpSuspensions.None.EndOf(unread, T0 + 30 * Hour))
            .Should().Be(((long?)null, (long?)null, T0 + 25 * Hour));
        (read.EndOf(unread, T0 + 2 * Hour), read.EndOf(unread, T0 + 30 * Hour))
            .Should().Be(((long?)null, T0 + 25 * Hour));
    }

    [Fact]
    public void EndOf_AnOpenSuspensionDatedAfterNow_IsOpen()
    {
        PumpSuspensions.None.EndOf(Span(2, null), T0 + Hour).Should().BeNull();
    }

    [Fact]
    public void None_HasNoSuspension()
    {
        PumpSuspensions.None.Until(long.MaxValue).Should().BeEmpty();
    }

    private static StateSpan Expired(double fromHours, double toHours)
    {
        var span = Span(fromHours, toHours);
        span.MarkExpired();
        return span;
    }

    [Fact]
    public void ASuspensionThatExpired_EndsAtTheFirstDeliveryAfterItsStart_AsAnOpenOneDoes()
    {
        Resumed(Expired(0, 24), [Temp(12, 1.0)], [BolusAt(10)]).Should().Equal((0, 10));
        Resumed(Expired(0, 24), [Temp(12, 1.0)], []).Should().Equal((0, 12));
        Resumed(Expired(0, 24), [], []).Should().Equal((0, 24));
        Resumed(Expired(0, 24), [], [BolusAt(25)]).Should().Equal((0, 24));
    }

    /// <summary>A person or a later status moved the end since, so it is not the one the suspension expired at.</summary>
    [Fact]
    public void ASuspensionWhoseExpiredEndMoved_KeepsTheEndItHas()
    {
        var span = Expired(0, 24);
        span.EndTimestamp = Start.AddHours(12);

        Resumed(span, [], [BolusAt(10)]).Should().Equal((0, 12));
        PumpSuspensions.Of([span]).ResumeWindows.Should().BeEmpty();
    }

    /// <summary>Statuses said suspended for all 30 hours. An open one is read for no longer than a day.</summary>
    [Fact]
    public void ASuspensionConfirmedForLongerThanADay_ReadsDeliveriesOnlyWhereAnOpenOneDoes()
    {
        PumpSuspensions.Of([Expired(0, 30), Expired(40, 45)]).ResumeWindows
            .Should().Equal((T0, T0 + 24 * Hour), (T0 + 40 * Hour, T0 + 45 * Hour));
        Resumed(Expired(0, 30), [], [BolusAt(26)], untilHours: 40).Should().Equal((0, 30));
    }

    [Fact]
    public void EndOf_ASuspensionThatExpired_IsTheEndTheBasalReadersGiveIt()
    {
        var span = Expired(0, 24);

        PumpSuspensions.Of([span]).ResumedBy([], [BolusAt(10)], []).EndOf(span, T0 + 30 * Hour).Should().Be(T0 + 10 * Hour);
        PumpSuspensions.Of([span]).ResumedBy([], [], []).EndOf(span, T0 + 30 * Hour).Should().Be(T0 + 24 * Hour);
        PumpSuspensions.None.EndOf(span, T0 + 30 * Hour).Should().Be(T0 + 24 * Hour);
    }

    [Fact]
    public void RecordedChanges_HoldWhatThePumpReported_AndNotAnInferredEnd()
    {
        var suspensions = PumpSuspensions.Of([Span(1, 2), Span(5, null)])
            .ResumedBy([], [new Bolus { Timestamp = Start.AddHours(7), Insulin = 1 }], []);

        Hours(suspensions.Until(T0 + 24 * Hour)).Should().Equal((1, 2), (5, 7));
        suspensions.RecordedChanges.Select(at => (at - T0) / (double)Hour).Should().BeEquivalentTo([1.0, 2.0, 5.0]);
    }
}
