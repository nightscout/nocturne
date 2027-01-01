using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.ChartData;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// One day read by the insulin report and by the daily profile, each through the steps its service takes: hourly
/// scheduled records at 1.0 U/h, stepping to 0.6 U/h at 11:00, with a two-hour extended bolus at 2.5 U/h from 10:00 and
/// a one-hour superbolus zero temp from 14:00. The temps report no scheduled rate, as AAPS sends them.
/// </summary>
public class ExtendedBolusReportAgreementTests
{
    private const long Hour = 3_600_000;
    private static readonly DateTime Start = new(2024, 6, 3, 0, 0, 0, DateTimeKind.Utc);
    private static readonly long From = new DateTimeOffset(Start).ToUnixTimeMilliseconds();
    private static readonly long To = From + 24 * Hour;

    private static readonly BasalSegment[] Schedule =
    [
        new(From - 48 * Hour, From + 11 * Hour, 1.0, 1.0, "Default"),
        new(From + 11 * Hour, To + 24 * Hour, 0.6, 0.6, "Default"),
    ];

    private static TempBasal Temp(int fromHour, int toHour, double rate, TempBasalOrigin origin) => new()
    {
        Id = Guid.NewGuid(),
        StartTimestamp = Start.AddHours(fromHour),
        EndTimestamp = Start.AddHours(toHour),
        Rate = rate,
        Origin = origin,
        Device = "pump",
    };

    private static List<TempBasal> Day() =>
    [
        .. Enumerable.Range(0, 24)
            .Where(h => h is not (10 or 11 or 14))
            .Select(h => Temp(h, h + 1, h < 11 ? 1.0 : 0.6, TempBasalOrigin.Scheduled)),
        Temp(10, 12, 2.5, TempBasalOrigin.ExtendedBolus),
        Temp(14, 15, 0, TempBasalOrigin.Superbolus),
    ];

    private static async Task<InsulinDeliveryStatistics> InsulinReportAsync(BasalSegment[] schedule, List<TempBasal>? day = null)
    {
        var temps = day ?? Day();
        await InsulinDeliveryReader.FillMissingScheduledRatesAsync(
            temps, BasalScheduleAccess.From(_ => Task.FromResult<ProfileBasalSchedule?>(new ProfileBasalSchedule(schedule, []))), CancellationToken.None);
        return new StatisticsService(TimeProvider.System).CalculateInsulinDeliveryStatistics(
            [], [], temps, PumpSuspensions.None, [], Start, Start.AddDays(1), To);
    }

    /// <summary>The schedule cut to the window asked for, as the service cuts it.</summary>
    private static IBasalSegmentService Segments(BasalSegment[] schedule)
    {
        var segments = new Mock<IBasalSegmentService>();
        segments
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) => schedule
                .Where(s => s.EndMills > from && s.StartMills < to)
                .Select(s => s with { StartMills = Math.Max(s.StartMills, from), EndMills = Math.Min(s.EndMills, to) })
                .ToAsyncEnumerable());
        return segments.Object;
    }

    private static async Task<DailyProfileRange> DailyProfileAsync(BasalSegment[] schedule, List<TempBasal>? day = null)
    {
        var (clipped, evidence) = NetInsulinAboveSchedule.ClipTempBasals(day ?? Day(), PumpSuspensions.None, To);
        var series = await new BasalSeriesBuilder(Segments(schedule), NullLogger<BasalSeriesBuilder>.Instance)
            .BuildAsync(clipped, From, To, [], null);
        var insulin = LoopAnalysisService.NetInsulinOf(
            NetInsulinAboveSchedule.DeliveredFromSeries(series, To, evidence),
            new ScheduledBasal(schedule, []).Segments(clipped), [], From, To, To, clipped);
        return DailyProfileCalculator.Calculate(
            new DailyProfileInputs { Zone = TimeZoneInfo.Utc, Insulin = insulin },
            LoopAnalysisMask.Build(new LoopAnalysisMasks(), From, To, TimeZoneInfo.Utc, new LoopAnalysisMaskSources()),
            From, To);
    }

    [Fact]
    public async Task BothReportsGiveTheSameBasalAndManualBolus()
    {
        var report = await InsulinReportAsync(Schedule);
        var profile = await DailyProfileAsync(Schedule);

        // 10 h at 1.0, 2 h of the extended bolus at the 1.0 it began on, and 11 h at 0.6
        report.TotalBasal.Should().Be(18.6);
        report.ManualBolus.Should().Be(3.0);
        var day = profile.Days.Single();
        day.DeliveredBasal.Should().BeApproximately(report.TotalBasal, 0.001);
        day.ManualBolus.Should().BeApproximately(report.ManualBolus, 0.001);
        profile.Summary.Insulin!.ManualBolus.Should().BeApproximately(report.ManualBolus, 0.001);
        profile.Summary.Insulin.DeliveredBasal.Should().BeApproximately(report.TotalBasal, 0.001);
    }

    [Fact]
    public async Task TheDailyProfileCountsOneManualBolusAndSpreadsItsInsulinOverItsDuration()
    {
        var slots = (await DailyProfileAsync(Schedule)).Slots;

        slots.Where(s => s.ManualBoluses!.EventsPerDay > 0).Select(s => (s.MinuteOfDay, s.ManualBoluses!.EventsPerDay))
            .Should().Equal((10 * 60, 1.0));
        var given = slots.Where(s => s.ManualBoluses!.MeanPerDay > 0).ToList();
        given.Select(s => s.MinuteOfDay).Should().Equal(Enumerable.Range(0, 24).Select(i => 10 * 60 + 5 * i));
        given.Should().OnlyContain(s => s.ManualBoluses!.MeanPerDay == 0.125 && s.DeliveredBasal!.P50 == 1.0
            && s.ManualTemp!.P50 == 0);
    }

    [Fact]
    public async Task TheDeliveredToScheduledRatioReadsTheExtendedBolusAsTheScheduleRunning()
    {
        var profile = await DailyProfileAsync(Schedule);

        // The superbolus hour is the only departure: 0.6 U of the 19.2 U scheduled
        profile.Summary.DeliveredToScheduledRatio.Should().BeApproximately(18.6 / 19.2, 0.0006);
        profile.Summary.NetLoopCorrectionPerDay.Should().Be(0);
    }

    [Fact]
    public async Task ASuperbolusStaysAManualTemp()
    {
        var profile = await DailyProfileAsync(Schedule);

        profile.Slots[14 * 12].ManualTemp!.P50.Should().Be(-0.6);
        profile.Slots[14 * 12].ManualBoluses!.MeanPerDay.Should().Be(0);
    }

    [Fact]
    public async Task WithNoScheduleBothReportsCountAllOfItAsBasal()
    {
        var report = await InsulinReportAsync([]);
        var profile = await DailyProfileAsync([]);

        report.ManualBolus.Should().Be(0);
        var day = profile.Days.Single();
        day.DeliveredBasal.Should().BeApproximately(report.TotalBasal, 0.001).And.BeApproximately(21.6, 0.001);
        day.ManualBolus.Should().Be(0);
        profile.Slots.Sum(s => s.ManualBoluses!.EventsPerDay).Should().Be(0);
    }

    /// <summary>
    /// The pump gives 1.5 U/h beside its basal from 10:00 to 12:00, and the loop sets a zero temp under the second hour,
    /// when the schedule has stepped down.
    /// </summary>
    [Fact]
    public async Task BothReportsGiveABolusBesideTheBasalWhole()
    {
        List<TempBasal> Beside()
        {
            var bolus = Temp(10, 12, 2.5, TempBasalOrigin.ExtendedBolus);
            (bolus.ExtendedBolusRate, bolus.ScheduledRate) = (1.5, 1.0);
            return [.. Day().Where(t => t.Origin != TempBasalOrigin.ExtendedBolus), bolus, Temp(11, 12, 0, TempBasalOrigin.Algorithm)];
        }

        var report = await InsulinReportAsync(Schedule, Beside());
        var profile = await DailyProfileAsync(Schedule, Beside());

        // 11 h at 1.0, one of them under the bolus, and 11 h at 0.6 from 12:00 on, but for the superbolus hour
        report.TotalBasal.Should().Be(17.6);
        report.ManualBolus.Should().Be(3.0);
        report.InsulinEventCount.Should().Be(report.BasalCount + 1);
        var day = profile.Days.Single();
        day.DeliveredBasal.Should().BeApproximately(report.TotalBasal, 0.001);
        day.ManualBolus.Should().BeApproximately(report.ManualBolus, 0.001);
        profile.Slots.Sum(s => s.ManualBoluses!.EventsPerDay).Should().Be(1);
        profile.Summary.NetLoopCorrectionPerDay.Should().BeApproximately(-0.6, 0.001, "the loop set the zero temp");
    }

    [Fact]
    public async Task ABolusStoredBeforeItsScheduleGetsTheScheduleUnderIt()
    {
        var bolus = Temp(10, 12, 1.5, TempBasalOrigin.ExtendedBolus);
        bolus.ExtendedBolusRate = 1.5;

        var report = await InsulinReportAsync(Schedule, [bolus]);

        (report.TotalBasal, report.ManualBolus).Should().Be((2.0, 3.0));
    }

    private static async Task<BasalPoint> FirstPointAsync(BasalSegment[] schedule, TempBasal temp, long from) =>
        (await new BasalSeriesBuilder(Segments(schedule), NullLogger<BasalSeriesBuilder>.Instance)
            .BuildAsync([temp], from, temp.EndMills!.Value, [], null)).Single();

    [Fact]
    public async Task TheChartSplitsTheExtendedBolusFromTheScheduleUnderIt()
    {
        var extended = Temp(10, 12, 2.5, TempBasalOrigin.ExtendedBolus);
        var split = await FirstPointAsync(Schedule, extended, extended.StartMills);
        (split.Origin, split.Rate, split.ScheduledRate, split.ExtendedBolusRate, split.FillColor).Should().Be(
            (BasalDeliveryOrigin.ExtendedBolus, 2.5, 1.0, 1.5, ChartColor.InsulinExtendedBolus));

        var manual = await FirstPointAsync(Schedule, Temp(10, 12, 2.5, TempBasalOrigin.Manual), extended.StartMills);
        (manual.ExtendedBolusRate, manual.FillColor).Should().Be((null, ChartColor.InsulinTempBasal));

        var whole = await FirstPointAsync([], extended, extended.StartMills);
        (whole.Origin, whole.Rate, whole.ExtendedBolusRate, whole.FillColor).Should().Be(
            (BasalDeliveryOrigin.ExtendedBolus, 2.5, null, ChartColor.InsulinTempBasal));
    }

    [Theory]
    [InlineData("bolus-1")]
    [InlineData(null)]
    public async Task TheChartDrawsTheExtendedBolusOfTwoSourcesOnTheScheduleAndNamesItsMarker(string? legacyId)
    {
        var bolus = new Bolus
        {
            Id = Guid.NewGuid(),
            LegacyId = legacyId,
            Timestamp = Start.AddHours(10).AddMinutes(-2),
            Insulin = 5,
            ImmediateInsulin = 2,
            BolusType = Core.Models.V4.BolusType.Dual,
            Duration = 120,
            DataSource = "glooko-connector",
        };
        var extended = Temp(10, 12, 2.5, TempBasalOrigin.ExtendedBolus);
        extended.MeasureAgainst(1.0);
        var temps = new ExtendedBolusCopies([extended], [bolus]).TempBasals;
        var pieces = ChartDataService.SelectDisplayTempBasals(temps, PumpSuspensions.None, From + 11 * Hour, To, To);

        var point = await FirstPointAsync(Schedule, pieces.Single(), From + 11 * Hour);

        (point.Rate, point.ScheduledRate, point.ExtendedBolusRate, point.Origin, point.FillColor).Should().Be(
            (1.0, 1.0, null, BasalDeliveryOrigin.Scheduled, ChartColor.InsulinBasal), "the bolus counts the rest");
        var drawn = point.Drawn!;
        (drawn.Rate, drawn.ExtendedBolusRate, drawn.Origin).Should().Be((2.5, 1.5, BasalDeliveryOrigin.ExtendedBolus));
        (drawn.FillColor, drawn.StrokeColor).Should().Be((ChartColor.InsulinExtendedBolus, ChartColor.InsulinExtendedBolus));
        (drawn.CountedByBolus!.Time, drawn.CountedByBolus.Insulin).Should().Be((bolus.Mills, 5));

        var span = ChartDataService.MapBasalDeliverySpans(pieces).Single();
        (span.Rate, span.Origin).Should().Be((1.0, BasalDeliveryOrigin.Scheduled));
        span.Drawn.Should().BeEquivalentTo(drawn);

        var other = new Bolus { Id = Guid.NewGuid(), Timestamp = bolus.Timestamp.AddMinutes(1), Insulin = 1 };
        var markers = ChartDataService.BuildBolusMarkers([bolus, other], pieces);
        markers.Select(m => m.ExtendedPartInBasal).Should().Equal(true, false);
        markers[0].TreatmentId.Should().Be(drawn.CountedByBolus.TreatmentId);
        (await FirstPointAsync(Schedule, Temp(10, 12, 2.5, TempBasalOrigin.ExtendedBolus), From + 10 * Hour))
            .Drawn.Should().BeNull("no bolus counts it");
    }

    [Fact]
    public async Task AChartThatOpensInsideTheExtendedBolusSplitsItAsAnyOther()
    {
        var opens = From + 11 * Hour + Hour / 2;
        var point = await FirstPointAsync(Schedule, Temp(10, 12, 2.5, TempBasalOrigin.ExtendedBolus), opens);

        (point.Timestamp, point.ScheduledRate, point.ExtendedBolusRate).Should().Be((opens, 1.0, 1.5));
    }
}
