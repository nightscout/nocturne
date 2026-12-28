using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class EventSeriesIobCobOverTests
{
    private const long Minute = 60_000;
    private const long Interval = 10 * Minute;
    private const long T0 = 1_750_000_200_000;

    private static IobCobTick Device(long at, double iob, double cob) =>
        new(at, iob, IobCobSource.Device, cob, IobCobSource.Device);

    private static EventSeries SeriesOf(params IobCobTick[] ticks) =>
        new(
            new DailyProfileInputs
            {
                Zone = TimeZoneInfo.Utc,
                Insulin = new NetInsulinAboveSchedule([], [], []),
                IobCob = ticks,
                IobCobIntervalMs = Interval,
            },
            IntervalSet.Empty);

    [Fact]
    public void WeightsEachTickByTheTimeItHoldsInsideTheWindow()
    {
        var series = SeriesOf(Device(T0, iob: 2, cob: 10), Device(T0 + Interval, iob: 8, cob: 40));

        var (iob, cob) = series.IobCobOver(T0 + 4 * Minute, T0 + 14 * Minute)!.Value;

        Assert.Equal((2.0 * 6 + 8.0 * 4) / 10, iob, 9);
        Assert.Equal((10.0 * 6 + 40.0 * 4) / 10, cob, 9);
    }

    [Fact]
    public void ATickHoldingTheWholeWindow_GivesItsOwnValues()
    {
        var series = SeriesOf(Device(T0, iob: 2, cob: 10), Device(T0 + Interval, iob: 8, cob: 40));

        var (iob, cob) = series.IobCobOver(T0 + 2 * Minute, T0 + 7 * Minute)!.Value;

        Assert.Equal(2.0, iob, 9);
        Assert.Equal(10.0, cob, 9);
    }

    [Fact]
    public void ANegativeIob_PullsTheMeanDown()
    {
        var series = SeriesOf(Device(T0, iob: -1, cob: 0), Device(T0 + Interval, iob: 3, cob: 0));

        var (iob, _) = series.IobCobOver(T0 + 5 * Minute, T0 + 15 * Minute)!.Value;

        Assert.Equal(1.0, iob, 9);
    }

    [Fact]
    public void WindowCoveredByStandingTicksForLessThanHalf_IsUnknown()
    {
        var series = SeriesOf(Device(T0, iob: 2, cob: 10), Device(T0 + Interval, iob: 8, cob: 40));

        Assert.NotNull(series.IobCobOver(T0, T0 + 40 * Minute));
        Assert.Null(series.IobCobOver(T0, T0 + 41 * Minute));
    }

    [Fact]
    public void ACalculatedTickOutsideCalculableTime_DoesNotStand()
    {
        var calculated = new IobCobTick(T0 + Interval, 8, IobCobSource.Calculated, 40, IobCobSource.Calculated);
        var series = SeriesOf(Device(T0, iob: 2, cob: 10), calculated);

        var (iob, cob) = series.IobCobOver(T0, T0 + 20 * Minute)!.Value;

        Assert.Equal(2.0, iob, 9);
        Assert.Equal(10.0, cob, 9);
    }

    [Fact]
    public void AnInstantInATickThatDoesNotStand_HasNoIobAndNoCob()
    {
        var calculated = new IobCobTick(T0 + Interval, 8, IobCobSource.Calculated, 40, IobCobSource.Calculated);
        var series = SeriesOf(Device(T0, iob: 2, cob: 10), calculated);

        Assert.Equal((2.0, 10.0), (series.IobAt(T0 + 5 * Minute), series.CobAt(T0 + 5 * Minute)));
        Assert.Null(series.IobAt(T0 + 15 * Minute));
        Assert.Null(series.CobAt(T0 + 15 * Minute));
    }
}
