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

        Unknown([unknown], Suspended(suspendedFrom, suspendedTo), Suspended(50, 50)).Should().Equal((10, endsAt));
    }

    [Fact]
    public void ARunningTempOfUnknownRate_IsNotUnknownAgainBetweenLaterSuspensions()
    {
        var unknown = Temp("pump", 10, 0, 0);
        (unknown.EndTimestamp, unknown.Rate) = (null, null);

        Unknown([unknown], Suspended(20, 30), Suspended(40, 45)).Should().Equal((10, 20));
    }

    [Fact]
    public void ATempOfUnknownRateWithAnEnd_KeepsItsTimeInASuspension()
    {
        var unknown = Temp("pump", 10, 40, 0);
        unknown.Rate = null;

        Unknown([unknown], Suspended(20, 30)).Should().Equal((10, 50));
    }

    private static StateSpan Suspended(int from, int to) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Category = StateSpanCategory.PumpMode,
        State = nameof(PumpModeState.Suspended),
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start + from * Minute).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start + to * Minute).UtcDateTime,
    };

    private static IEnumerable<(int From, int To)> Unknown(TempBasal[] temps, params StateSpan[] suspensions) =>
        StatisticsService.ClipOverlappingTempBasals(temps, PumpSuspensions.Of(suspensions), Start + 60 * Minute)
            .Where(p => p.Rate is null)
            .Select(p => ((int)((p.StartMills - Start) / Minute), (int)((p.EndMills!.Value - Start) / Minute)));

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
