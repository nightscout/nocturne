using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Models.V4;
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
        var readings = Of(aps: [new ApsIobCobPoint(At(2), 1.5, 10, null, default)]);

        Assert.Null(readings.At(Now, live: false).Iob);
        Assert.Null(readings.At(Now, live: false).Cob);
        Assert.Equal(1.5, readings.At(Now, live: true).Iob?.Iob);
        Assert.Equal(10, readings.At(Now, live: true).Cob?.Cob);
    }

    [Fact]
    public void ALiveInstant_TakesNothingStampedMoreThanTheSkewAllowanceLater()
    {
        var readings = Of(aps: [new ApsIobCobPoint(At(6), 1.5, 10, null, default)]);

        Assert.Null(readings.At(Now, live: true).Iob);
    }

    [Fact]
    public void ASnapshot_CountsForThirtyMinutes()
    {
        Assert.Equal(1.5, Of(aps: [new ApsIobCobPoint(At(-30), 1.5, null, null, default)]).At(Now, live: false).Iob?.Iob);
        Assert.Null(Of(aps: [new ApsIobCobPoint(At(-31), 1.5, null, null, default)]).At(Now, live: false).Iob);
    }

    [Fact]
    public void TheApsSnapshot_HoldsBeforeTheNewerPumpSnapshot()
    {
        var device = Of(aps: [new ApsIobCobPoint(At(-4), 1.5, null, null, default)], pump: [new PumpIobPoint(At(-1), 0.7, null)])
            .At(Now, live: false);

        Assert.Equal(DeviceSource.Aps, device.Iob?.Source);
        Assert.Equal(1.5, device.Iob?.Iob);
    }

    [Fact]
    public void EachComponent_TakesTheFirstSourceThatReportsIt()
    {
        var device = Of(aps: [new ApsIobCobPoint(At(-2), null, 12, null, default)], pump: [new PumpIobPoint(At(-3), 0.7, null)])
            .At(Now, live: false);

        Assert.Equal(DeviceSource.Pump, device.Iob?.Source);
        Assert.Equal(0.7, device.Iob?.Iob);
        Assert.Equal(DeviceSource.Aps, device.Cob?.Source);
        Assert.Equal(12, device.Cob?.Cob);
    }

    [Fact]
    public void OnlyTheNewestSnapshotOfASource_Counts()
    {
        var device = Of(aps: [new ApsIobCobPoint(At(-10), 1.5, 8, null, default), new ApsIobCobPoint(At(-2), null, 12, null, default)])
            .At(Now, live: false);

        Assert.Null(device.Iob);
        Assert.Equal(12, device.Cob?.Cob);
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
    public void APumpReportingOnlyBolusIob_CountsItAsItsTotal()
    {
        var device = Of(pump: [new PumpIobPoint(At(-2), null, 0.4)]).At(Now, live: false);

        Assert.Equal(0.4, device.Iob?.Iob);
        Assert.Null(device.Cob);
    }
}
