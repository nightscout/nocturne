using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// Which of two overlapping sources delivered, where neither names an automated insulin delivery app in
/// its device, so only the one rule under test can decide.
/// </summary>
public class DeliveredStreamRankingTests
{
    private const long Minute = 60 * 1000;
    private const long Start = 1_750_000_200_000;

    [Theory]
    [InlineData(TempBasalOriginEvidence.Snapshot, false)]
    [InlineData(null, true)]
    public void TheStreamThatHoldsOneTempOfTheLoop_BeatsOneWithMoreRecords(TempBasalOriginEvidence? evidence, bool linked)
    {
        TempBasal[] loop = [Temp("pump-a", 0, 15, 2), Temp("pump-a", 15, 15, 2)];
        loop[1].OriginEvidence = evidence;
        loop[1].ApsSnapshotId = linked ? Guid.NewGuid() : null;

        Delivered([.. Mirror(), .. loop]).Should().Equal(("pump-a", 0, 15), ("pump-a", 15, 30));
    }

    [Fact]
    public void TheStreamThatHoldsOneTempOfAnAidUploader_BeatsOneWithMoreRecords()
    {
        TempBasal[] uploader = [Temp("pump-a", 0, 15, 2), Temp("pump-a", 15, 15, 2)];
        uploader[1].App = "AAPS";

        Delivered([.. Mirror(), .. uploader]).Should().Equal(("pump-a", 0, 15), ("pump-a", 15, 30));
    }

    [Fact]
    public void AStreamThatHoldsOneTempJudgedByAnotherDevice_LosesToOneWithFewerRecords()
    {
        var copy = Mirror();
        copy[1].OriginEvidence = TempBasalOriginEvidence.OtherDevice;

        Delivered([.. copy, Temp("pump-a", 0, 30, 2)]).Should().Equal(("pump-a", 0, 30));
    }

    [Fact]
    public void TwoPumpsOfOneName_AreToldApartByTheirDeviceId_SoATempOfOneDoesNotEndTheOthers()
    {
        var first = Temp("pump", 0, 30, 2);
        var second = Temp("pump", 10, 5, 3);
        (first.DeviceId, second.DeviceId) = (Guid.NewGuid(), Guid.NewGuid());

        Delivered([first, second]).Should().Equal(("pump", 0, 30));
    }

    /// <summary>The copy is stamped up to two loop cycles late and closed, and its source has an earlier record.</summary>
    [Theory]
    [InlineData(7, 60)]
    [InlineData(10, 60)]
    [InlineData(11, 11)]
    public void ARunningTemp_IsNotEndedByItsCopyWithinTenMinutes(int copiedAt, int endsAt)
    {
        var running = Temp("loop", 0, 0, 2);
        (running.EndTimestamp, running.App) = (null, "Trio");

        Delivered([running, Temp("mirror", -30, 5, 1), Temp("mirror", copiedAt, 5, 2)])
            .Where(p => p.Device == "loop").Should().Equal(("loop", 0, endsAt));
    }

    [Fact]
    public void ARunningTemp_IsNotEndedByASourceWhoseFirstCopyStartsWithIt()
    {
        var running = Temp("loop", 0, 0, 2);
        (running.EndTimestamp, running.App) = (null, "Trio");

        Delivered([running, Temp("mirror", 0, 5, 2), Temp("mirror", 5, 30, 2)]).Should().Equal(("loop", 0, 60));
    }

    [Fact]
    public void ARunningTempOfAnOldPump_EndsAtTheFirstRecordOfANewOne_AlsoWithinTheMirrorTolerance()
    {
        var running = Temp("old", 20, 0, 2);
        running.EndTimestamp = null;

        Delivered([Temp("old", 0, 10, 1), Temp("old", 10, 10, 1), running, Temp("new", 25, 30, 1), Temp("new", 40, 10, 1)])
            .Should().Equal(("old", 0, 10), ("old", 10, 20), ("old", 20, 25), ("new", 25, 40), ("new", 40, 50));
    }

    [Fact]
    public void ARunningTempOfUnknownRate_IsNotEndedByASuspensionBeforeIt()
    {
        var unknown = Temp("pump", 10, 0, 0);
        (unknown.EndTimestamp, unknown.Rate) = (null, null);

        UnknownTimes([unknown], Suspended(0, 5)).Should().Equal((10, 60));
    }

    [Fact]
    public void ARunningTempOfUnknownRate_IsNotUnknownAgainBetweenLaterSuspensions()
    {
        var unknown = Temp("pump", 10, 0, 0);
        (unknown.EndTimestamp, unknown.Rate) = (null, null);

        UnknownTimes([unknown], Suspended(20, 30), Suspended(40, 45)).Should().Equal((10, 20));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATempOfNoKnownRate_HidesNothingKnownOfALowerStream_OpenOrEnded(bool ended)
    {
        var unknown = Unknown("loop", 2, 60);
        unknown.App = "AAPS";
        var known = Temp("pump-a", 0, 120, 1);
        if (ended)
            known.EndTimestamp = At(60);
        else
            unknown.EndTimestamp = null;

        var pieces = Clip([known, unknown], until: 60);

        pieces.Should().ContainSingle();
        (pieces[0].Device, pieces[0].Rate, pieces[0].StartTimestamp).Should().Be(("pump-a", 1.0, At(0)));
    }

    [Fact]
    public void AnEndedTempOfNoKnownRate_KeepsTheTimeNoOtherTempCovers()
    {
        var unknown = Unknown("loop", 0, 30);
        unknown.App = "AAPS";

        Rates([unknown, Temp("pump-a", 10, 10, 1)])
            .Should().Equal(("loop", 0, 10, null), ("pump-a", 10, 20, 1.0), ("loop", 20, 30, null));
    }

    [Fact]
    public void AnEndedTempOfNoKnownRate_StillEndsTheKnownTempOfItsOwnStream()
    {
        Rates([Temp("pump-a", 0, 60, 1), Unknown("pump-a", 20, 30)])
            .Should().Equal(("pump-a", 0, 20, 1.0), ("pump-a", 20, 30, null));
    }

    [Fact]
    public void AnEndedSuspendedTempWithNoRate_IsZeroAndHidesALowerStream()
    {
        var suspended = Unknown("loop", 10, 20);
        (suspended.App, suspended.Origin) = ("AAPS", TempBasalOrigin.Suspended);

        Rates([suspended, Temp("pump-a", 0, 30, 1)])
            .Should().Equal(("pump-a", 0, 10, 1.0), ("loop", 10, 20, 0.0), ("pump-a", 20, 30, 1.0));
    }

    [Fact]
    public void AnEndedTempOfNoKnownRate_ThatBeganBeforeASuspension_IsZeroDuringIt()
    {
        Rates([Unknown("pump-a", 0, 30)], Suspended(10, 20))
            .Should().Equal(("pump-a", 0, 10, null), (null, 10, 20, 0.0), ("pump-a", 20, 30, null));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    public void AnEndedTempOfNoKnownRate_ThatBeginsInASuspension_StaysUnknown(int from)
    {
        Rates([Unknown("pump-a", from, 25)], Suspended(10, 20))
            .Where(p => p.Rate is null).Should().Equal(("pump-a", from, 25, null));
    }

    [Theory]
    [InlineData(17, 25)]
    [InlineData(18, 18)]
    public void AnEndedTempOfNoKnownRate_ThatBeginsInASuspension_StaysUnknownInOneThatOverlapsItButNotInTheNext(
        int secondFrom, int unknownTo)
    {
        Rates([Unknown("pump-a", 12, 25)], Suspended(10, 18), Suspended(secondFrom, 30))
            .Where(p => p.Rate is null).Should().Equal(("pump-a", 12, unknownTo, null));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    public void AnEndedTempOfNoKnownRate_ThatBeginsInASuspension_IsZeroInTheNextOne(int from)
    {
        Rates([Unknown("pump-a", from, 40)], Suspended(10, 20), Suspended(30, 35)).Where(p => p.From >= from)
            .Should().Equal(("pump-a", from, 30, null), (null, 30, 35, 0.0), ("pump-a", 35, 40, null));
    }

    [Fact]
    public void WhereTheResumeWasLost_TheNextTempOfNoKnownRateIsUnknownAgain()
    {
        var suspended = Suspended(10, 0);
        suspended.EndTimestamp = null;

        Rates([Unknown("pump-a", 0, 30), Unknown("pump-a", 30, 50)], suspended).Should().Equal(
            ("pump-a", 0, 10, null), (null, 10, 30, 0.0), ("pump-a", 30, 50, null), (null, 50, 60, 0.0));
    }

    [Theory]
    [InlineData("pump-b")]
    [InlineData("pump-0")]
    public void ATempOfNoKnownRateFromBeforeASuspension_DoesNotHideOneThatBeginsInIt(string other)
    {
        Rates([Unknown("pump-a", 0, 30), Unknown(other, 15, 25)], Suspended(10, 40)).Should().Equal(
            ("pump-a", 0, 10, null), (null, 10, 15, 0.0), (other, 15, 25, null), (null, 25, 40, 0.0));
    }

    [Fact]
    public void ATempOfAKnownRate_KeepsItsPartOfASuspensionThatOneOfNoKnownRateRunsInto()
    {
        Rates([Unknown("pump-a", 0, 30), Temp("pump-b", 5, 10, 1)], Suspended(10, 40)).Should().Equal(
            ("pump-a", 0, 5, null), ("pump-b", 5, 15, 1.0), (null, 15, 40, 0.0));
    }

    [Fact]
    public void TwoStreamsOfNoKnownRate_CoverTheirTimeOnce()
    {
        Rates([Unknown("pump-a", 0, 20), Unknown("pump-b", 10, 30)])
            .Should().Equal(("pump-a", 0, 20, null), ("pump-b", 20, 30, null));
    }

    [Fact]
    public void ATempOfNoKnownRate_EndsTheOpenTempOfALowerStream()
    {
        var unknown = Unknown("loop", 20, 60);
        unknown.App = "AAPS";
        var open = Temp("pump-a", 0, 60, 1);
        open.EndTimestamp = null;

        Rates([open, unknown]).Should().Equal(("pump-a", 0, 20, 1.0), ("loop", 20, 60, null));
    }

    /// <summary>A copy with an end and no rate, within ten minutes, says how long the open temp ran.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    public void AnOpenTemp_RunsToTheEndOfACopyOfNoKnownRate(int copiedAt)
    {
        Rates([Open("pump-a", 0), Copy(copiedAt, 20)]).Should().Equal(("pump-a", 0, 20, 1.0));
    }

    [Fact]
    public void AnOpenTemp_EndsAtTheStartOfARecordOfNoKnownRateMoreThanTenMinutesLater()
    {
        Rates([Open("pump-a", 0), Copy(11, 20)]).Should().Equal(("pump-a", 0, 11, 1.0), ("loop", 11, 20, null));
    }

    [Fact]
    public void AnOpenTemp_EndsAtTheStartOfARecordOfAKnownRateWithinTenMinutes()
    {
        var known = Copy(2, 20);
        known.Rate = 0.5;

        Rates([Open("pump-a", 0), known]).Should().Equal(("pump-a", 0, 2, 1.0), ("loop", 2, 20, 0.5));
    }

    [Fact]
    public void AnOpenTemp_RunsOnPastAnOpenCopyOfNoKnownRate_For24HoursAtMost()
    {
        var copy = Copy(2, 0);
        copy.EndTimestamp = null;

        Rates([Open("pump-a", 0), copy]).Should().Equal(("pump-a", 0, 60, 1.0));
        Clip([Open("pump-a", 0), copy], until: 48 * 60)[0].EndTimestamp.Should().Be(At(24 * 60));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(0.5, false)]
    public void AnOpenTemp_EndsWhereTheNextRecordOfTheOtherSourceReplacesTheCopy(double? rate, bool openCopy)
    {
        var copy = Copy(2, 30);
        if (openCopy)
            copy.EndTimestamp = null;
        var next = Copy(7, 20);
        next.Rate = rate;

        Rates([Open("pump-a", 0), copy, next]).Should().Equal(("pump-a", 0, 7, 1.0), ("loop", 7, 20, rate));
    }

    [Fact]
    public void AnOpenTemp_RunsToTheEndOfACopyWhoseSourceCancelsItsOwnLastTempThen()
    {
        var cancel = Copy(2, 2);

        Rates([Open("pump-a", 0), Copy(2, 20), cancel]).Should().Equal(("pump-a", 0, 20, 1.0));
        Rates([Open("pump-a", 0), cancel]).Should().Equal(("pump-a", 0, 2, 1.0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public void AnOpenTemp_RunsToTheEndOfACopyThatStartsWithItOrBeforeIt(int copiedAt)
    {
        Rates([Open("pump-a", 0), Copy(copiedAt, 20)]).Last().Should().Be(("pump-a", 0, 20, 1.0));
        Rates([Open("pump-a", 0), Copy(-11, 20)]).Last().Should().Be(("pump-a", 0, 60, 1.0));
    }

    /// <summary>The copy is the record that starts at 0 or just before; the one five minutes later is another temp.</summary>
    [Theory]
    [InlineData(0, null, 5, 35)]
    [InlineData(0, null, 30, 35)]
    [InlineData(0, null, 5, null)]
    [InlineData(1, null, 30, 35)]
    [InlineData(0, 0.5, 5, 35)]
    public void AnOpenTemp_EndsAtTheRecordAfterItsCopy(int openAt, double? copyRate, int copyTo, int? nextTo)
    {
        var copy = Copy(0, copyTo);
        copy.Rate = copyRate;
        var next = Copy(5, nextTo ?? 0);
        if (nextTo is null)
            next.EndTimestamp = null;

        Rates([Open("pump-a", openAt), copy, next]).Where(p => p.Rate == 1.0)
            .Should().Equal(copyRate is null ? [("pump-a", openAt, 5, 1.0)] : []);
    }

    [Fact]
    public void AnOpenTemp_HasTheCopyThatStartsNearest()
    {
        Rates([Open("pump-a", 4), Copy(0, 30), Copy(5, 35)]).Where(p => p.Rate is not null)
            .Should().Equal(("pump-a", 4, 35, 1.0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARecordThatIsTheCopyOfTheTempBefore_DoesNotEndTheOpenOneAfterIt(bool cancelled)
    {
        TempBasal[] before = cancelled ? [Temp("pump-a", -5, 5, 2), Temp("pump-a", -1, 0, 0)] : [Temp("pump-a", -5, 5, 2)];

        Rates([.. before, Open("pump-a", 0), Copy(-4, 1)]).Last().Should().Be(("pump-a", 0, 60, 1.0));
    }

    [Fact]
    public void ACancelBeforeAnOpenTemp_IsNotWhatACopyThatStartsBeforeItCopies()
    {
        Rates([Temp("pump-a", -3, 0, 0), Open("pump-a", 0), Copy(-2, 20)]).Last().Should().Be(("pump-a", 0, 20, 1.0));
    }

    [Fact]
    public void ARecordTheOpenTempReplacedAtItsOwnStart_LeavesItItsCopy()
    {
        Rates([Temp("pump-a", 0, 30, 2), Open("pump-a", 0), Copy(-2, 20)]).Last().Should().Be(("pump-a", 0, 20, 1.0));
    }

    [Fact]
    public void AnOpenTemp_RunsOnPastTheEndOfACopyOfAKnownRateThatStartsWithIt()
    {
        var known = Copy(0, 20);
        known.Rate = 0.5;

        Rates([Open("pump-a", 0), known]).Should().Equal(("loop", 0, 20, 0.5), ("pump-a", 20, 60, 1.0));
    }

    [Fact]
    public void ARecordThatEndedBeforeTheOpenTemp_IsNotItsCopy()
    {
        Rates([Open("pump-a", 0), Copy(-2, 0), Copy(3, 20)]).Last().Should().Be(("pump-a", 0, 20, 1.0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OfTwoRecordsOfOneSourceAtOneStart_TheOneOfAKnownRateRuns_WhateverTheirOrder(bool reversed)
    {
        var known = Copy(2, 30);
        known.Rate = 3;
        TempBasal[] both = reversed ? [known, Copy(2, 20)] : [Copy(2, 20), known];

        Rates([Open("pump-a", 0), .. both]).Take(2).Should().Equal(("pump-a", 0, 2, 1.0), ("loop", 2, 30, 3.0));
    }

    [Fact]
    public void AnOpenTemp_RunsToTheEndOfTheFirstRecordOfALowerSource_WhenItHasNoKnownRate()
    {
        var open = Open("loop", 0);
        open.App = "AAPS";

        Rates([open, Unknown("pump-a", 5, 20)]).Should().Equal(("loop", 0, 20, 1.0));
    }

    private static TempBasal Open(string device, int from)
    {
        var temp = Temp(device, from, 0, 1);
        temp.EndTimestamp = null;
        return temp;
    }

    /// <summary>A record of no known rate from a source that outranks every other here.</summary>
    private static TempBasal Copy(int from, int to)
    {
        var temp = Unknown("loop", from, to);
        temp.App = "AAPS";
        return temp;
    }

    private static StateSpan Suspended(int from, int to) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Category = StateSpanCategory.PumpMode,
        State = nameof(PumpModeState.Suspended),
        StartTimestamp = At(from),
        EndTimestamp = At(to),
    };

    private static IEnumerable<(int From, int To)> UnknownTimes(TempBasal[] temps, params StateSpan[] suspensions) =>
        Rates(temps, suspensions).Where(p => p.Rate is null).Select(p => (p.From, p.To));

    private static TempBasal Unknown(string device, int from, int to)
    {
        var temp = Temp(device, from, to - from, 0);
        temp.Rate = null;
        return temp;
    }

    private static IEnumerable<(string? Device, int From, int To, double? Rate)> Rates(TempBasal[] temps, params StateSpan[] suspensions) =>
        Clip(temps, 60, suspensions)
            .Select(p => (p.Device, (int)((p.StartMills - Start) / Minute), (int)((p.EndMills!.Value - Start) / Minute), p.DeliveredRate()));

    private static List<TempBasal> Clip(TempBasal[] temps, int until, params StateSpan[] suspensions) =>
        StatisticsService.ClipOverlappingTempBasals(temps, PumpSuspensions.Of(suspensions), Start + until * Minute);

    private static DateTime At(int minute) => DateTimeOffset.FromUnixTimeMilliseconds(Start + minute * Minute).UtcDateTime;

    /// <summary>Three temps over the half hour, which would win by count.</summary>
    private static TempBasal[] Mirror() => [Temp("pump-b", 0, 10, 1), Temp("pump-b", 10, 10, 1), Temp("pump-b", 20, 10, 1)];

    private static IEnumerable<(string? Device, int From, int To)> Delivered(TempBasal[] temps) =>
        StatisticsService.ClipOverlappingTempBasals(temps, PumpSuspensions.None, Start + 60 * Minute)
            .Select(p => (p.Device, (int)((p.StartMills - Start) / Minute), (int)((p.EndMills!.Value - Start) / Minute)));

    private static TempBasal Temp(string device, int from, int minutes, double rate) => new()
    {
        Id = Guid.NewGuid(),
        Device = device,
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start + from * Minute).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start + (from + minutes) * Minute).UtcDateTime,
        Rate = rate,
    };
}
