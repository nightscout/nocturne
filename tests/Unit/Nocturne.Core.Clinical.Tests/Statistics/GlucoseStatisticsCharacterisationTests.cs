using FluentAssertions;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

/// <summary>
/// Pins the numeric output of every statistic that is computed from a shared variance, median,
/// A1C or glucose-zone rule, at full double precision rather than at the one decimal place the
/// responses round to. The expected values were derived from the published formulae independently
/// of the implementation, so a divisor, a bound, or an inclusive edge that moves is reported here
/// as a wrong number rather than as a rounding coincidence.
/// </summary>
public class GlucoseStatisticsCharacterisationTests
{
    private readonly StatisticsService _service = new(TimeProvider.System);

    /// <summary>
    /// A day's worth of readings that rises through the target band into hyperglycaemia and falls
    /// back through hypoglycaemia, so mean, variance, MAGE's turning points and the risk metrics
    /// all have something to bite on.
    /// </summary>
    private static readonly double[] DayCurve =
    [
        95, 102, 118, 143, 167, 189, 201, 187, 165, 142, 128, 115,
        104, 98, 88, 76, 68, 61, 55, 52, 63, 84, 110, 134,
    ];

    /// <summary>
    /// One reading on each side of, and one exactly on, every default zone bound: 54, 70, 140
    /// (tight-target top), 180 and 250.
    /// </summary>
    private static readonly double[] ZoneEdges =
    [
        53, 54, 69, 70, 139, 140, 141, 179, 180, 181, 250, 251,
    ];

    #region Sample-divisor standard deviation

    [Fact]
    public void CalculateBasicStats_PinsSampleStandardDeviationAndMedian()
    {
        var result = _service.CalculateBasicStats(DayCurve);

        result.Count.Should().Be(24);
        result.Mean.Should().Be(114.4);
        result.Median.Should().Be(107.0);
        result.Min.Should().Be(52);
        result.Max.Should().Be(201);

        // sqrt(sum((v - 114.4)^2) / 23) = 44.19110671892568, rounded to one decimal.
        // CalculateMean rounds before the deviations are taken, so the centre is 114.4, not 114.375.
        result.StandardDeviation.Should().Be(44.2);
    }

    [Theory]
    [InlineData(new double[] { }, 0d, 0d)]
    [InlineData(new[] { 123d }, 123d, 123d)]
    [InlineData(new[] { 100d, 100d, 100d, 100d }, 100d, 100d)]
    public void CalculateBasicStats_PinsZeroStandardDeviationForDegenerateSeries(
        double[] values,
        double expectedMean,
        double expectedMedian)
    {
        var result = _service.CalculateBasicStats(values);

        result.Mean.Should().Be(expectedMean);
        result.Median.Should().Be(expectedMedian);
        result.StandardDeviation.Should().Be(0);
    }

    [Fact]
    public void CalculateBasicStats_PinsMedianOfAnOddLengthSeries()
    {
        _service.CalculateBasicStats([70d, 90d, 250d]).Median.Should().Be(90);
    }

    [Fact]
    public void CalculateGlycemicVariability_PinsSampleStandardDeviationAndDerivedMetrics()
    {
        var result = _service.CalculateGlycemicVariability(
            DayCurve, EntriesEveryFiveMinutes(DayCurve), TimeZoneInfo.Utc)!;

        // Unlike CalculateBasicStats this centres on the unrounded mean 114.375, giving
        // sqrt(sum((v - 114.375)^2) / 23) = 44.19109933990741.
        result.StandardDeviation.Should().Be(44.2);
        result.CoefficientOfVariation.Should().Be(38.6);

        // The two excursions exceeding the sample SD 44.191099 are 106 and 149.
        result.MeanAmplitudeGlycemicExcursions.Should().Be(127.5);

        // One UTC day: the low risk of 52 plus the high risk of 201.
        result.AverageDailyRiskRange.Should().Be(Math.Round(Risk(52) + Risk(201), 1));
        result.EstimatedA1c.Should().BeApproximately(5.612369337979094, 1e-12);
    }

    /// <summary>
    /// Every metric's clinical band has its best end at or near zero, so absent data is reported
    /// as absent rather than as a defaulted instance a consumer would band as excellent control.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void CalculateGlycemicVariability_PinsNullBelowTwoReadings(int readingCount)
    {
        var values = DayCurve.Take(readingCount).ToArray();

        _service.CalculateGlycemicVariability(values, EntriesEveryFiveMinutes(values), timeZone: null)
            .Should().BeNull();
    }

    /// <summary>
    /// The timestamped entries are counted separately from the values, so a series that clears the
    /// aggregate's floor can still leave a timestamp-driven metric under its own.
    /// </summary>
    [Fact]
    public void CalculateGlycemicVariability_PinsTheTimestampedMetricsWithoutEntries()
    {
        var result = _service.CalculateGlycemicVariability([100d, 120d], [], TimeZoneInfo.Utc);

        result.Should().NotBeNull();
        Metrics(result!).Should().HaveCount(MetricCount)
            .And.NotContain(metric => double.IsNaN(metric.Value));
        result!.LabilityIndex.Should().Be(0);
        result.AverageDailyRiskRange.Should().Be(0);
        result.MeanTotalDailyChange.Should().Be(0);
        result.TimeInFluctuation.Should().Be(0);

        // No pair of entries survives the 15-minute gap test, so the ideal distance is zero and
        // GVI reports its floor rather than dividing by it.
        result.GlycemicVariabilityIndex.Should().Be(1.0);
    }

    /// <summary>
    /// Guards <see cref="Metrics"/> against reflecting over nothing, which would make every
    /// assertion over the set pass vacuously.
    /// </summary>
    private const int MetricCount = 14;

    private static IEnumerable<KeyValuePair<string, double>> Metrics(GlycemicVariability variability) =>
        typeof(GlycemicVariability)
            .GetProperties()
            .Where(property => property.PropertyType.IsAssignableTo(typeof(double?)) && !property.Name.EndsWith("Target"))
            .Select(property =>
                KeyValuePair.Create(property.Name, Convert.ToDouble(property.GetValue(variability))));

    #endregion

    #region Sample-divisor variability metrics

    /// <summary>
    /// The mean is 117 and the squared deviations sum to 2780, so the sample SD is sqrt(695) =
    /// 26.36 and the population SD sqrt(556) = 23.58. The two 25 mg/dL excursions fall between
    /// them, so only the 60 mg/dL rise clears the sample threshold.
    /// </summary>
    [Fact]
    public void CalculateMage_UsesTheSampleStandardDeviationAsTheExcursionThreshold()
    {
        _service.CalculateMAGE([100d, 125d, 100d, 160d, 100d]).Should().Be(60);
    }

    [Fact]
    public void CalculateMage_PinsZeroWhenNoExcursionExceedsTheStandardDeviation()
    {
        _service.CalculateMAGE([100d, 100d, 100d, 100d]).Should().Be(0);
    }

    [Theory]
    [InlineData(new[] { 100d, 120d })]
    [InlineData(new double[] { })]
    public void CalculateMage_PinsZeroBelowThreeReadings(double[] values)
    {
        _service.CalculateMAGE(values).Should().Be(0);
    }

    /// <summary>
    /// Mean 120, sample SD sqrt(800 / 2) = 20, so J = 0.001 * 140^2. The population SD
    /// sqrt(800 / 3) would give 18.59.
    /// </summary>
    [Fact]
    public void CalculateJIndex_IsWojcickiWithTheSampleStandardDeviation()
    {
        _service.CalculateJIndex([100d, 120d, 140d], 120).Should().BeApproximately(19.6, 1e-9);
    }

    /// <summary>
    /// An empty series has no mean or spread, so it reports zero rather than a J-Index of
    /// whatever mean the caller passed.
    /// </summary>
    [Fact]
    public void CalculateJIndex_PinsZeroForAnEmptySeries()
    {
        _service.CalculateJIndex([], 0).Should().Be(0);
    }

    [Fact]
    public void CalculateSiteChangeImpact_PinsTheSampleStandardDeviationPerBucket()
    {
        var siteChange = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        var deviceEvents = new[]
        {
            new DeviceEvent { Timestamp = siteChange, EventType = DeviceEventType.SiteChange },
            new DeviceEvent { Timestamp = siteChange.AddDays(10), EventType = DeviceEventType.SiteChange },
        };

        // Only these three land inside a site-change window; the rest exist solely to clear the
        // hundred-reading sufficiency floor.
        var inBucket = new[] { 100d, 130d, 190d };
        var entries = inBucket
            .Select((value, index) => new SensorGlucose
            {
                Mgdl = value,
                Timestamp = siteChange.AddMinutes(index + 1),
            })
            .Concat(Enumerable.Range(0, 100).Select(index => new SensorGlucose
            {
                Mgdl = 120,
                Timestamp = siteChange.AddDays(-90).AddMinutes(index * 5),
            }))
            .ToList();

        var result = _service.CalculateSiteChangeImpact(entries, deviceEvents);

        var bucket = result.DataPoints.Should().ContainSingle().Subject;
        bucket.MinutesFromChange.Should().Be(0);
        bucket.Count.Should().Be(3);
        bucket.AverageGlucose.Should().Be(140);

        // sqrt((1600 + 100 + 2500) / 2) = 45.8257569495584, rounded to one decimal.
        bucket.StdDev.Should().Be(45.8);
    }

    #endregion

    #region Average daily risk range

    private static readonly TimeZoneInfo PlusTen =
        TimeZoneInfo.CreateCustomTimeZone("UTC+10", TimeSpan.FromHours(10), "UTC+10", "UTC+10");

    /// <summary>
    /// Three days at UTC+10. The first local day runs from 14:00 UTC on 28 February to 14:00 UTC on
    /// 1 March, so its low and its high fall on different UTC days.
    /// </summary>
    private static readonly SensorGlucose[] ThreeLocalDays =
    [
        Reading(60, new DateTime(2026, 2, 28, 20, 0, 0, DateTimeKind.Utc)),
        Reading(90, new DateTime(2026, 2, 28, 23, 30, 0, DateTimeKind.Utc)),
        Reading(250, new DateTime(2026, 3, 1, 3, 0, 0, DateTimeKind.Utc)),
        Reading(70, new DateTime(2026, 3, 1, 15, 0, 0, DateTimeKind.Utc)),
        Reading(200, new DateTime(2026, 3, 1, 23, 0, 0, DateTimeKind.Utc)),
        Reading(300, new DateTime(2026, 3, 2, 5, 0, 0, DateTimeKind.Utc)),
        Reading(50, new DateTime(2026, 3, 2, 16, 0, 0, DateTimeKind.Utc)),
        Reading(180, new DateTime(2026, 3, 3, 1, 0, 0, DateTimeKind.Utc)),
    ];

    [Fact]
    public void CalculateAdrr_AveragesEachLocalDaysLargestLowAndHighRisk()
    {
        var expected = (
            (Risk(60) + Risk(250))
            + (Risk(70) + Risk(300))
            + (Risk(50) + Risk(180))
        ) / 3;

        _service.CalculateADRR(ThreeLocalDays, PlusTen).Should().BeApproximately(expected, 1e-9);
        expected.Should().BeApproximately(35.98125069865323, 1e-9);
    }

    /// <summary>
    /// A day with no reading on one side of 112.5 mg/dL contributes no risk from that side.
    /// </summary>
    [Fact]
    public void CalculateAdrr_WithoutAZone_IsNullRatherThanBoundedOnUtcDays()
    {
        _service.CalculateADRR(ThreeLocalDays, timeZone: null).Should().BeNull();
    }

    [Fact]
    public void CalculateGlycemicVariability_WithoutAZone_WithholdsOnlyTheAverageDailyRiskRange()
    {
        var result = _service.CalculateGlycemicVariability(
            DayCurve, EntriesEveryFiveMinutes(DayCurve), timeZone: null)!;

        result.AverageDailyRiskRange.Should().BeNull();
        result.StandardDeviation.Should().Be(44.2);
        result.LowBloodGlucoseIndex.Should().BeGreaterThan(0);
    }

    [Fact]
    public void CalculateAdrr_PinsZeroWithoutAReading()
    {
        _service.CalculateADRR([], PlusTen).Should().Be(0);
    }

    private static double Risk(double mgdl) =>
        10 * Math.Pow(1.509 * (Math.Pow(Math.Log(mgdl), 1.084) - 5.381), 2);

    private static SensorGlucose Reading(double mgdl, DateTime timestamp) =>
        new() { Mgdl = mgdl, Timestamp = timestamp };

    #endregion

    #region Estimated A1C

    [Theory]
    [InlineData(0d, 0d)]
    [InlineData(100d, 5.111498257839721)]
    [InlineData(114.375d, 5.612369337979094)]
    [InlineData(154d, 6.99303135888502)]
    public void CalculateEstimatedA1C_PinsTheFormula(double meanGlucose, double expected)
    {
        _service.CalculateEstimatedA1C(meanGlucose).Should().BeApproximately(expected, 1e-12);
    }

    /// <summary>
    /// The string form takes the mean from <c>CalculateMean</c>, which rounds to one decimal first,
    /// so 114.375 is centred at 114.4 and the two entry points do not share an input.
    /// </summary>
    [Theory]
    [InlineData(new double[] { }, "0.0")]
    [InlineData(new[] { 100d }, "5.1")]
    [InlineData(new[] { 154d }, "7.0")]
    public void CalculateEstimatedHbA1C_PinsTheFormattedFormula(double[] values, string expected)
    {
        _service.CalculateEstimatedHbA1C(values).Should().Be(expected);
    }

    [Fact]
    public void CalculateEstimatedHbA1C_PinsTheRoundedMeanItCentresOn()
    {
        // CalculateMean gives 114.4, so the result is (114.4 + 46.7) / 28.7 = 5.6132..., not the
        // 5.6124... that the unrounded 114.375 would give. Both format as "5.6"; the pin is that
        // the string comes from the same formula as the double.
        _service.CalculateEstimatedHbA1C(DayCurve).Should().Be("5.6");
        _service.CalculateEstimatedA1C(114.4).Should().BeApproximately(5.613240418118468, 1e-12);
    }

    #endregion

    #region Five-zone bucketing

    [Fact]
    public void CalculateTimeInRange_PinsEveryDefaultZoneBoundAndItsInclusivity()
    {
        var result = _service.CalculateTimeInRange(EntriesEveryFiveMinutes(ZoneEdges));

        // 53 | 54, 69 | 70, 139, 140, 141, 179, 180 | 181, 250 | 251
        result.Percentages.VeryLow.Should().BeApproximately(8.333333333333332, 1e-12);
        result.Percentages.Low.Should().BeApproximately(16.666666666666664, 1e-12);
        result.Percentages.Target.Should().Be(50);
        result.Percentages.High.Should().BeApproximately(16.666666666666664, 1e-12);
        result.Percentages.VeryHigh.Should().BeApproximately(8.333333333333332, 1e-12);

        // The tight band is [70, 140] and overlaps the target band rather than partitioning it.
        result.Percentages.TightTarget.Should().Be(25);

        result.Durations.VeryLow.Should().Be(5);
        result.Durations.Low.Should().Be(10);
        result.Durations.Target.Should().Be(30);
        result.Durations.TightTarget.Should().Be(15);
        result.Durations.High.Should().Be(10);
        result.Durations.VeryHigh.Should().Be(5);

        // The ascending edges are one excursion below target and one above. Neither spends fifteen
        // minutes beyond its level 2 bound, so both are level 1.
        result.Episodes.VeryLow.Should().Be(0);
        result.Episodes.Low.Should().Be(1);
        result.Episodes.High.Should().Be(1);
        result.Episodes.VeryHigh.Should().Be(0);
    }

    /// <summary>
    /// The per-range statistics partition on different bounds from the percentages above: the low
    /// bucket is everything under <c>Low</c>, so it swallows the very-low readings, and the high
    /// bucket is everything over <c>TargetTop</c>, so it swallows the very-high ones.
    /// </summary>
    [Fact]
    public void CalculateTimeInRange_PinsPerRangeStatisticsOnTheSampleDivisor()
    {
        var result = _service.CalculateTimeInRange(EntriesEveryFiveMinutes(ZoneEdges));

        result.RangeStats.Low.PeriodName.Should().Be("Low");
        result.RangeStats.Low.ReadingCount.Should().Be(3);
        result.RangeStats.Low.Mean.Should().Be(58.7);
        result.RangeStats.Low.Median.Should().Be(54);
        result.RangeStats.Low.StandardDeviation.Should().Be(9.0);
        result.RangeStats.Low.TimeInRange.Should().Be(25);
        result.RangeStats.Low.Min.Should().Be(53);
        result.RangeStats.Low.Max.Should().Be(69);

        result.RangeStats.Target.PeriodName.Should().Be("In Range");
        result.RangeStats.Target.ReadingCount.Should().Be(6);
        result.RangeStats.Target.Mean.Should().Be(141.5);
        result.RangeStats.Target.Median.Should().Be(140.5);
        result.RangeStats.Target.StandardDeviation.Should().Be(40.0);
        result.RangeStats.Target.TimeInRange.Should().Be(50);

        result.RangeStats.High.PeriodName.Should().Be("High");
        result.RangeStats.High.ReadingCount.Should().Be(3);
        result.RangeStats.High.Mean.Should().Be(227.3);
        result.RangeStats.High.Median.Should().Be(250);
        result.RangeStats.High.StandardDeviation.Should().Be(40.1);
        result.RangeStats.High.TimeInRange.Should().Be(25);
    }

    /// <summary>
    /// Custom thresholds where <c>Low</c> sits above <c>TargetBottom</c>: the exclusive chain and
    /// the target band are counted independently, so readings between the two are counted twice
    /// and the percentages sum past 100.
    /// </summary>
    [Fact]
    public void CalculateTimeInRange_PinsTheOverlapBetweenTheLowChainAndTheTargetBand()
    {
        var thresholds = new GlycemicThresholds
        {
            VeryLow = 50,
            Low = 90,
            TargetBottom = 70,
            TargetTop = 160,
            TightTargetBottom = 70,
            TightTargetTop = 140,
            High = 160,
            VeryHigh = 240,
        };

        var result = _service.CalculateTimeInRange(
            EntriesEveryFiveMinutes([49, 75, 120, 200, 300]), thresholds);

        result.Percentages.VeryLow.Should().Be(20);
        result.Percentages.Low.Should().Be(20);
        result.Percentages.Target.Should().Be(40);
        result.Percentages.High.Should().Be(20);
        result.Percentages.VeryHigh.Should().Be(20);
    }

    /// <summary>
    /// Custom thresholds where <c>VeryHigh</c> sits below <c>TargetTop</c>. The chain reaches
    /// <c>&gt; VeryHigh</c> before <c>&gt; TargetTop</c>, so both 120 — which no other bound
    /// admits — and 200 — which <c>&gt; TargetTop</c> would take first, were the two tested the
    /// other way round — are very high, in the percentages, the durations and the episode count
    /// alike.
    /// </summary>
    [Fact]
    public void CalculateTimeInRange_PinsVeryHighAheadOfHighWhenTheThresholdsAreInverted()
    {
        var thresholds = new GlycemicThresholds { TargetTop = 180, High = 180, VeryHigh = 100 };

        var result = _service.CalculateTimeInRange(EntriesEveryFiveMinutes([120, 200, 200]), thresholds);

        result.Percentages.VeryHigh.Should().Be(100);
        result.Percentages.High.Should().Be(0);
        result.Durations.VeryHigh.Should().Be(15);
        result.Durations.High.Should().Be(0);
        result.Episodes.VeryHigh.Should().Be(1);
        result.Episodes.High.Should().Be(0);
    }

    [Fact]
    public void CalculateTimeInRange_PinsAnEmptyResultForNoReadings()
    {
        var result = _service.CalculateTimeInRange([]);

        result.Percentages.Target.Should().Be(0);
        result.Durations.Target.Should().Be(0);
        result.Episodes.High.Should().Be(0);
        result.RangeStats.Target.ReadingCount.Should().Be(0);
    }

    #endregion

    #region Hourly consensus bands

    [Fact]
    public void CalculateAveragedStats_PinsEveryConsensusBandBoundAndItsInclusivity()
    {
        var entries = EntriesEveryFiveMinutes(ZoneEdges);

        var hour = _service.CalculateAveragedStats(entries, TimeZoneInfo.Utc).Single(stats => stats.Hour == 0);

        // 53 | 54, 69 | 70, 139, 140 | 141, 179, 180 | 181, 250 | 251
        hour.Count.Should().Be(12);
        hour.TimeInRange.VeryLow.Should().Be(8.3);
        hour.TimeInRange.Low.Should().Be(16.7);
        hour.TimeInRange.TightTarget.Should().Be(25);
        hour.TimeInRange.AboveTightTarget.Should().Be(25);
        hour.TimeInRange.High.Should().Be(16.7);
        hour.TimeInRange.VeryHigh.Should().Be(8.3);
    }

    [Fact]
    public void CalculateAveragedStats_HourlyBandsAgreeWithTheWindowTimeInRange()
    {
        var entries = EntriesEveryFiveMinutes(ZoneEdges);

        var hour = _service.CalculateAveragedStats(entries, TimeZoneInfo.Utc).Single(stats => stats.Hour == 0);
        var window = _service.CalculateTimeInRange(entries).Percentages;

        hour.TimeInRange.VeryLow.Should().Be(Math.Round(window.VeryLow, 1));
        hour.TimeInRange.Low.Should().Be(Math.Round(window.Low, 1));
        hour.TimeInRange.TightTarget.Should().Be(Math.Round(window.TightTarget, 1));
        (hour.TimeInRange.TightTarget + hour.TimeInRange.AboveTightTarget)
            .Should().Be(Math.Round(window.Target, 1));
        hour.TimeInRange.High.Should().Be(Math.Round(window.High, 1));
        hour.TimeInRange.VeryHigh.Should().Be(Math.Round(window.VeryHigh, 1));
    }

    [Fact]
    public void CalculateAveragedStats_ClassifiesOnTheEdgesOfThePopulationTheAnalysisIsJudgedAgainst()
    {
        var entries = EntriesEveryFiveMinutes(ZoneEdges);
        var thresholds = _service.HourlyBandThresholds(DiabetesPopulation.PregnancyType1);

        var hour = _service.CalculateAveragedStats(entries, TimeZoneInfo.Utc, DiabetesPopulation.PregnancyType1).Single(stats => stats.Hour == 0);
        var window = _service.CalculateTimeInRange(entries, thresholds).Percentages;

        (thresholds.TargetBottom, thresholds.TargetTop).Should().Be((63, 140));
        // 53 | 54 | 69, 70, 139, 140 | 141, 179, 180, 181, 250 | 251
        hour.TimeInRange.VeryLow.Should().Be(8.3);
        hour.TimeInRange.Low.Should().Be(8.3);
        hour.TimeInRange.TightTarget.Should().Be(33.3);
        hour.TimeInRange.AboveTightTarget.Should().Be(0);
        hour.TimeInRange.High.Should().Be(41.7);
        hour.TimeInRange.VeryHigh.Should().Be(8.3);
        (hour.TimeInRange.TightTarget + hour.TimeInRange.AboveTightTarget).Should().Be(Math.Round(window.Target, 1));
        hour.TimeInRange.Low.Should().Be(Math.Round(window.Low, 1));
    }

    [Fact]
    public void CalculateAveragedStats_PinsZeroedBandsForAnEmptyHour()
    {
        var hour = _service.CalculateAveragedStats([], TimeZoneInfo.Utc).Single(stats => stats.Hour == 7);

        hour.Count.Should().Be(0);
        hour.DayCount.Should().Be(0);
        hour.TimeInRange.VeryLow.Should().Be(0);
        hour.TimeInRange.VeryHigh.Should().Be(0);
    }

    #endregion

    private static List<SensorGlucose> EntriesEveryFiveMinutes(IEnumerable<double> values)
    {
        var start = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        return values
            .Select((value, index) => new SensorGlucose
            {
                Mgdl = value,
                Timestamp = start.AddMinutes(index * 5),
            })
            .ToList();
    }
}
