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
