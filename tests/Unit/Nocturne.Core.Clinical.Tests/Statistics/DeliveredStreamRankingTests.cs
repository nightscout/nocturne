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
    public void ARunningTempOfAnOldPump_EndsAtTheFirstRecordOfANewOne()
    {
        var running = Temp("old", 20, 0, 2);
        running.EndTimestamp = null;

        Delivered([Temp("old", 0, 10, 1), Temp("old", 10, 10, 1), running, Temp("new", 25, 30, 1), Temp("new", 40, 10, 1)])
            .Should().Equal(("old", 0, 10), ("old", 10, 20), ("old", 20, 25), ("new", 25, 40), ("new", 40, 50));
    }

    [Theory]
    [InlineData(30, 40, 30)]
    [InlineData(0, 5, 60)]
    public void ARunningTempOfUnknownRate_EndsAtTheFirstSuspensionChangeAfterIt(int suspendedFrom, int suspendedTo, int endsAt)
    {
        var unknown = Temp("pump", 10, 0, 0);
        (unknown.EndTimestamp, unknown.Rate) = (null, null);

        UnknownTimes([unknown], Suspended(suspendedFrom, suspendedTo), Suspended(50, 50)).Should().Equal((10, endsAt));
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
    public void AnEndedTempOfNoKnownRate_KeepsItsPartOfASuspension()
    {
        var suspension = new StateSpan
        {
            Id = Guid.NewGuid().ToString(),
            Category = StateSpanCategory.PumpMode,
            State = nameof(PumpModeState.Suspended),
            StartTimestamp = At(10),
            EndTimestamp = At(20),
        };

        Rates([Unknown("pump-a", 0, 15)], suspension)
            .Should().Equal(("pump-a", 0, 15, null), (null, 15, 20, 0.0));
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
