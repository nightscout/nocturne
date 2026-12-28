using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Treatments;

public class DeviceReadingsTests
{
    private const long Minute = 60 * 1000;
    private const long Now = 1_750_000_200_000;

    private static DateTime At(long minutesFromNow) =>
        DateTimeOffset.FromUnixTimeMilliseconds(Now + minutesFromNow * Minute).UtcDateTime;

    private static DeviceReadings Of(ApsIobCobPoint[]? aps = null, PumpIobPoint[]? pump = null) =>
        DeviceReadings.Of(aps, pump);

    [Fact]
    public void APastInstant_DoesNotTakeALaterSnapshot_ButALiveOneDoes()
    {
        var readings = Of(aps: [SeriesPoints.Aps(At(2), 1.5, 10)]);

        Assert.Null(readings.At(Now, live: false).Iob);
        Assert.Null(readings.At(Now, live: false).Cob);
        Assert.Equal(1.5, readings.At(Now, live: true).Iob?.Iob);
        Assert.Equal(10, readings.At(Now, live: true).Cob?.Cob);
    }

    [Fact]
    public void ALiveInstant_TakesNothingStampedMoreThanTheSkewAllowanceLater()
    {
        var readings = Of(aps: [SeriesPoints.Aps(At(6), 1.5, 10)]);

        Assert.Null(readings.At(Now, live: true).Iob);
    }

    [Fact]
    public void ASnapshot_CountsForThirtyMinutes()
    {
        Assert.Equal(1.5, Of(aps: [SeriesPoints.Aps(At(-30), 1.5)]).At(Now, live: false).Iob?.Iob);
        Assert.Null(Of(aps: [SeriesPoints.Aps(At(-31), 1.5)]).At(Now, live: false).Iob);
    }

    [Fact]
    public void EachComponent_TakesTheFirstSourceThatReportsIt()
    {
        var device = Of(aps: [SeriesPoints.Aps(At(-2), null, 12)], pump: [SeriesPoints.Pump(At(-3), 0.7)])
            .At(Now, live: false);

        Assert.Equal(DeviceSource.Pump, device.Iob?.Source);
        Assert.Equal(0.7, device.Iob?.Iob);
        Assert.Equal(DeviceSource.Aps, device.Cob?.Source);
        Assert.Equal(12, device.Cob?.Cob);
    }

    private static readonly Guid StatusA = Guid.NewGuid();
    private static readonly Guid StatusB = Guid.NewGuid();

    private static DeviceReading ApsIob(
        long statusMinutes, long? iobMinutes, double? iob, string name = DeviceReading.OpenApsName, Guid? status = null) =>
        new(Now + statusMinutes * Minute, DeviceSource.Aps, iob, Name: name,
            IobMills: iobMinutes is { } m ? Now + m * Minute : null, CorrelationId: status);

    private static DeviceReading PumpIob(long statusMinutes, double? iob, Guid? status = null) =>
        new(Now + statusMinutes * Minute, DeviceSource.Pump, iob, Name: "Pump", CorrelationId: status);

    private static double? IobAt(DeviceReading[] aps, DeviceReading[] pump, bool live = false) =>
        new DeviceReadings(aps, pump).At(Now, live).Iob?.Iob;

    [Fact]
    public void TheIob_ComesFromTheSnapshotWithTheLatestIobTime_NotTheLatestStatus()
    {
        Assert.Equal(2.2, IobAt([ApsIob(-5, -5, 2.2), ApsIob(-1, -8, 1.1)], []));
    }

    [Fact]
    public void TheIob_OfSnapshotsWithEqualIobTimes_ComesFromTheLaterStatus()
    {
        Assert.Equal(2.2, IobAt([ApsIob(-5, -6, 1.1), ApsIob(-3, -6, 2.2)], []));
    }

    [Fact]
    public void TheIob_IsStatusDatedWhereTheSnapshotGivesNoIobTime()
    {
        Assert.Equal(1.1, IobAt([ApsIob(-4, null, 1.1), ApsIob(-1, -6, 2.2)], []));
    }

    [Fact]
    public void ALoopIob_BeatsANewerOpenApsIob()
    {
        Assert.Equal(1.1, IobAt([ApsIob(-20, -20, 1.1, DeviceReading.LoopName), ApsIob(-1, -1, 2.2)], []));
        Assert.Equal(1.1, IobAt([ApsIob(-20, -20, 1.1, DeviceReading.LoopName)], [PumpIob(-1, 2.2)]));
    }

    [Fact]
    public void AmongLoopIobs_TheLatestIobTimeWins()
    {
        Assert.Equal(2.2, IobAt(
            [ApsIob(-10, -9, 2.2, DeviceReading.LoopName), ApsIob(-2, -12, 1.1, DeviceReading.LoopName), ApsIob(-1, -1, 3.3)],
            []));
    }

    [Fact]
    public void TheIob_HasNoTenMinuteCutoff()
    {
        Assert.Equal(1.1, IobAt([ApsIob(-2, -25, 1.1)], []));
    }

    [Fact]
    public void TheIobWindow_IsByStatusTime_NotIobTime()
    {
        Assert.Null(IobAt([ApsIob(-31, -1, 1.1)], []));
        Assert.Equal(1.1, IobAt([ApsIob(-30, -45, 1.1)], []));
        Assert.Null(IobAt([ApsIob(1, -1, 1.1)], []));
    }

    [Fact]
    public void TheIob_SkipsANewerSnapshotThatReportsNone()
    {
        Assert.Equal(1.5, IobAt([ApsIob(-10, -10, 1.5), ApsIob(-2, -2, null)], []));
    }

    [Fact]
    public void APumpIob_GivesWayToTheApsIobOfItsOwnStatus()
    {
        Assert.Equal(1.5, IobAt([ApsIob(-1, -6, 1.5, status: StatusA)], [PumpIob(-1, 0.7, StatusA)]));
    }

    [Fact]
    public void APumpIob_StandsForItsStatusWhenTheApsSnapshotOfThatStatusReportsNone()
    {
        Assert.Equal(0.7, IobAt([ApsIob(-1, null, null, status: StatusA), ApsIob(-4, -4, 1.5)], [PumpIob(-1, 0.7, StatusA)]));
    }

    [Fact]
    public void APumpIobOfAnotherStatus_CompetesByItsStatusTime()
    {
        Assert.Equal(0.7, IobAt([ApsIob(-1, -6, 1.5, status: StatusA)], [PumpIob(-3, 0.7, StatusB)]));
        Assert.Equal(0.7, IobAt([ApsIob(-1, -6, 1.5)], [PumpIob(-3, 0.7)]));
        Assert.Equal(1.5, IobAt([ApsIob(-1, -6, 1.5, status: StatusA)], [PumpIob(-7, 0.7, StatusB)]));
    }

    [Fact]
    public void AnEmptyCorrelationId_TiesNoPumpToAnApsSnapshot()
    {
        Assert.Equal(0.7, IobAt([ApsIob(-1, -6, 1.5, status: Guid.Empty)], [PumpIob(-3, 0.7, Guid.Empty)]));
    }

    [Fact]
    public void APumpIob_IsNotTiedToAnApsSnapshotOutsideTheWindow()
    {
        Assert.Equal(0.7, IobAt([ApsIob(-31, -1, 1.5, status: StatusA)], [PumpIob(-3, 0.7, StatusA)]));
    }

    [Fact]
    public void AnApsAndAPumpIobOfEqualTimes_GiveTheApsIob()
    {
        Assert.Equal(1.5, IobAt([ApsIob(-3, null, 1.5)], [PumpIob(-3, 0.7)]));
    }

    [Fact]
    public void ThePumpIob_IgnoresSnapshotsOutsideTheWindowOnBothSides()
    {
        Assert.Equal(0.7, IobAt([], [PumpIob(-31, 9), PumpIob(-3, 0.7), PumpIob(1, 8)]));
    }

    [Fact]
    public void ThePoints_CarryWhatTheIobRuleReads()
    {
        var status = Guid.NewGuid();
        var aps = new ApsIobCobPoint(
            At(-1), 1.5, null, null, new ApsCobFacts(AidAlgorithm.Trio),
            IobMills: Now - 6 * Minute, BolusIob: 0.4, BasalIob: 0.2, IobActivity: 0.01, Device: "openaps://phone",
            CorrelationId: status);

        var device = Of(aps: [aps], pump: [new PumpIobPoint(At(-1), 0.7, 0.3, "pump", status)]).At(Now, live: false);

        Assert.Equal(
            new DeviceReading(
                Now - Minute, DeviceSource.Aps, 1.5, null, 0.4, 0.2, DeviceReading.OpenApsName, "openaps://phone",
                Now - 6 * Minute, 0.01, null, status, AidAlgorithm.Trio),
            device.Iob);
    }

    [Fact]
    public void APumpPoint_CarriesItsDevice()
    {
        var device = Of(pump: [new PumpIobPoint(At(-2), 0.7, 0.3, "pump://x", null)]).At(Now, live: false);

        Assert.Equal(
            new DeviceReading(Now - 2 * Minute, DeviceSource.Pump, 0.7, BolusIob: 0.3, Name: "Pump", Device: "pump://x"),
            device.Iob);
    }

    [Theory]
    [InlineData(-5L, -7L)]
    [InlineData(-25L, -4L)]
    [InlineData(-5L, null)]
    public void AReading_HoldsUntilTheLastInstantThatChoosesIt(long statusMinutes, long? cobMinutes)
    {
        var readings = OfReadings(Aps(statusMinutes, cobMinutes, 12) with { Iob = 1.5 });
        var chosen = readings.At(Now, live: true);
        var iobUntil = chosen.Iob!.Value.IobHoldsUntil;
        var cobUntil = chosen.Cob!.Value.CobHoldsUntil;

        Assert.NotNull(readings.At(iobUntil, live: true).Iob);
        Assert.Null(readings.At(iobUntil + 1, live: true).Iob);
        Assert.NotNull(readings.At(cobUntil, live: true).Cob);
        Assert.Null(readings.At(cobUntil + 1, live: true).Cob);
    }

    private static DeviceReading Aps(long statusMinutes, long? cobMinutes, double? cob) =>
        new(Now + statusMinutes * Minute, DeviceSource.Aps, null, cob, CobMills: cobMinutes is { } m ? Now + m * Minute : null);

    private static DeviceReadings OfReadings(params DeviceReading[] aps) => new(aps, []);

    [Fact]
    public void TheCob_ComesFromTheSnapshotWithTheLatestCobTime_NotTheLatestStatus()
    {
        var device = OfReadings(Aps(-1, -8, 11), Aps(-5, -5, 22)).At(Now, live: false);

        Assert.Equal(22, device.Cob?.Cob);
    }

    [Fact]
    public void TheCob_OfSnapshotsWithEqualCobTimes_ComesFromTheLaterStatus()
    {
        var device = OfReadings(Aps(-5, -6, 11), Aps(-3, -6, 22)).At(Now, live: false);

        Assert.Equal(22, device.Cob?.Cob);
    }

    [Fact]
    public void TheCob_SkipsANewerSnapshotThatReportsNone()
    {
        var device = OfReadings(Aps(-4, -4, 11), Aps(-1, -1, null)).At(Now, live: false);

        Assert.Equal(11, device.Cob?.Cob);
    }

    [Fact]
    public void TheCob_IsStatusDatedWhereTheSnapshotGivesNoCobTime()
    {
        var device = OfReadings(Aps(-9, null, 11), Aps(-1, -12, 22)).At(Now, live: false);

        Assert.Equal(11, device.Cob?.Cob);
    }

    [Fact]
    public void TheCob_CountsForTenMinutesFromItsOwnTime()
    {
        Assert.Equal(11, OfReadings(Aps(-1, -10, 11)).At(Now, live: false).Cob?.Cob);
        Assert.Null(OfReadings(Aps(-1, -11, 11)).At(Now, live: false).Cob);
    }

    [Fact]
    public void TheCobCutoff_DoesNotApplyToIob()
    {
        var reading = new DeviceReading(Now - 25 * Minute, DeviceSource.Aps, 1.5, 11);

        var device = OfReadings(reading).At(Now, live: false);

        Assert.Equal(1.5, device.Iob?.Iob);
        Assert.Null(device.Cob);
    }

    [Fact]
    public void TheCob_OfASnapshotOutsideTheWindow_IsNotChosenEvenWithAFreshCobTime()
    {
        Assert.Null(OfReadings(Aps(-31, -5, 11)).At(Now, live: false).Cob);
    }

    [Fact]
    public void TheCob_IgnoresSnapshotsOutsideTheWindowOnBothSides()
    {
        var readings = OfReadings(
            Aps(-45, 0, 99), Aps(-31, 0, 98),
            Aps(-9, -9, 11), Aps(-4, -6, 22),
            Aps(1, 0, 97), Aps(40, 0, 96));

        Assert.Equal(22, readings.At(Now, live: false).Cob?.Cob);
    }

    [Fact]
    public void TheCob_OfAnInstantAlreadyPast_IgnoresALaterSnapshot()
    {
        Assert.Equal(11, OfReadings(Aps(-9, -9, 11), Aps(1, 1, 22)).At(Now, live: false).Cob?.Cob);
    }

    [Fact]
    public void TheCob_OfASnapshotStampedExactlyAtTheWindowStart_Counts()
    {
        Assert.Equal(11, OfReadings(Aps(-30, -5, 11)).At(Now, live: false).Cob?.Cob);
    }

    [Fact]
    public void TheCob_OfASnapshotStampedExactlyAtTheSkewAllowance_CountsForALiveInstant()
    {
        var skewMinutes = DeviceClockSkew.ToleranceMs / Minute;

        Assert.Equal(11, OfReadings(Aps(skewMinutes, 0, 11)).At(Now, live: true).Cob?.Cob);
    }

    [Fact]
    public void APumpStatusWithNoIob_DoesNotHideAnOlderIob()
    {
        Assert.Equal(1.1, IobAt([ApsIob(-5, null, 1.1)], [PumpIob(-1, null)]));
        Assert.Null(IobAt([], [PumpIob(-1, null)]));
    }

    [Fact]
    public void AnIob_HoldsForThirtyMinutesAfterItsStatus_HoweverOldTheIobWasThen()
    {
        var readings = new DeviceReadings([ApsIob(0, -5, 1.1)], []);

        var until = readings.At(Now, live: false).Iob!.Value.IobHoldsUntil;

        Assert.Equal(Now + 30 * Minute, until);
        Assert.NotNull(readings.At(until, live: false).Iob);
        Assert.Null(readings.At(until + 1, live: false).Iob);
    }

    [Fact]
    public void APumpReportingOnlyBolusIob_CountsItAsItsTotal()
    {
        var device = Of(pump: [SeriesPoints.Pump(At(-2), null, 0.4)]).At(Now, live: false);

        Assert.Equal(0.4, device.Iob?.Iob);
        Assert.Null(device.Cob);
    }
}
