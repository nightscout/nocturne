using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.Services.Identity;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// <see cref="ReviewFiguresReader"/> states the figures <see cref="RangeAnalyticsReader.ReadAsync"/> gives for the
/// same readings, from reads of only the readings.
/// </summary>
[Trait("Category", "Unit")]
public class ReviewFiguresReaderTests
{
    private static readonly DateTime To = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime From = To.AddDays(-14);
    private static readonly DateTime PreviousFrom = From.AddDays(-14);

    private static readonly IReadOnlySet<PeriodComparisonMetric> ReviewMetrics = new HashSet<PeriodComparisonMetric>
    {
        PeriodComparisonMetric.TirTarget,
        PeriodComparisonMetric.Gmi,
        PeriodComparisonMetric.Cv,
        PeriodComparisonMetric.Gri,
        PeriodComparisonMetric.CgmActivePercent,
    };

    [Fact]
    public async Task The_figures_equal_the_full_read_of_both_periods_when_the_previous_period_is_reliable()
    {
        await AssertSameFiguresAsync(Series(current: 3, previous: 1));
    }

    [Fact]
    public async Task The_figures_equal_the_full_read_when_the_previous_period_is_not_reliable()
    {
        var figures = await AssertSameFiguresAsync(Series(current: 3, previous: 1, previousDays: 2));

        figures.PreviousIsReliable.Should().BeFalse();
    }

    [Fact]
    public async Task The_figures_equal_the_full_read_when_the_previous_period_has_no_data()
    {
        var figures = await AssertSameFiguresAsync(Series(current: 3, previous: 1, previousDays: 0));

        figures.PreviousIsReliable.Should().BeFalse();
        figures.Comparison.PeriodA.HasData.Should().BeFalse();
    }

    [Fact]
    public async Task The_figures_equal_the_full_read_when_the_period_has_no_data()
    {
        await AssertSameFiguresAsync(Series(current: 3, previous: 1, currentDays: 0));
    }

    [Fact]
    public async Task The_figures_equal_the_full_read_for_a_population_with_its_own_range()
    {
        await AssertSameFiguresAsync(Series(current: 3, previous: 1), DiabetesPopulation.Elderly);
    }

    private static async Task<ReviewFigures> AssertSameFiguresAsync(
        Func<DateTime, DateTime, IReadOnlyList<SensorGlucose>> series,
        DiabetesPopulation population = TargetGroups.Default)
    {
        var statistics = new StatisticsService(TimeProvider.System);
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(r => r.GetTimezoneAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync("Australia/Sydney");
        var glucose = new Mock<ISensorGlucoseRepository>();
        glucose
            .Setup(r => r.GetForAnalyticsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .Returns((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _,
                DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                Task.FromResult<IEnumerable<SensorGlucose>>(series(from!.Value, to!.Value)));
        glucose
            .Setup(r => r.CountByPatientDeviceAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var records = new Mock<IPatientRecordRepository>();
        records.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(population);

        var services = new ServiceCollection();
        services.AddScoped<ScopeConnection>();
        services.AddScoped<INocturneDbContextFactory>(_ =>
            new TenantOverviewTestKit.ScopeContextFactory(TenantOverviewTestKit.NewOptions(), () => Guid.NewGuid()));
        using var provider = services.BuildServiceProvider();

        var clock = new TenantClockResolver(
            therapy.Object, new CategoryReadContext(), new ShareClockDouble(therapy.Object),
            Mock.Of<ILogger<TenantClockResolver>>());
        var range = new RangeAnalyticsReader(
            glucose.Object,
            Mock.Of<IBolusRepository>(),
            Mock.Of<ICarbIntakeRepository>(),
            Mock.Of<IPatientDeviceRepository>(),
            statistics,
            clock,
            Mock.Of<IActiveProfileResolver>(),
            Mock.Of<ITargetRangeScheduleRepository>(),
            new InsulinDeliveryReader(
                Mock.Of<IBolusRepository>(),
                Mock.Of<ICarbIntakeRepository>(),
                Mock.Of<ITempBasalRepository>(),
                Mock.Of<IBasalInjectionRepository>(),
                MockStateSpans.Empty().Object,
                MockBasalSegments.None().Object,
                statistics,
                TimeProvider.System),
            TimeProvider.System,
            NullLogger<RangeAnalyticsReader>.Instance);
        var lean = new ReviewFiguresReader(
            provider.GetRequiredService<ScopeConnection>(), records.Object, glucose.Object, clock, range, statistics);

        var figures = await lean.ReadAsync(From, To, PreviousFrom, CancellationToken.None);

        var current = await range.ReadAsync(From, To, population, patientDeviceId: null, CancellationToken.None);
        var previous = await range.ReadAsync(PreviousFrom, From, population, patientDeviceId: null, CancellationToken.None);
        var noInsulin = new InsulinDeliveryStatistics();
        var expected = PeriodComparisonCalculator.Build(new(previous, noInsulin), new(current, noInsulin), GlucoseUnit.MgDl);

        figures.Population.Should().Be(population);
        figures.Current.Analysis.TimeInRange.Percentages.Should().BeEquivalentTo(current.Analysis.TimeInRange.Percentages);
        figures.Current.Analysis.Reliability.Should().BeEquivalentTo(current.Analysis.Reliability);
        figures.Current.AveragedStats.Should().BeEquivalentTo(current.AveragedStats);
        figures.Comparison.PeriodA.Should().BeEquivalentTo(expected.PeriodA);
        figures.Comparison.PeriodB.Should().BeEquivalentTo(expected.PeriodB);
        figures.Comparison.Metrics.Where(m => ReviewMetrics.Contains(m.Metric)).Should()
            .BeEquivalentTo(expected.Metrics.Where(m => ReviewMetrics.Contains(m.Metric)))
            .And.HaveCount(ReviewMetrics.Count);
        figures.PreviousIsReliable.Should().Be(previous.Analysis.Reliability?.MeetsReliabilityCriteria == true);
        if (figures.Current.Analysis.BasicStats.Count > 0)
        {
            figures.Current.Analysis.GlycemicVariability!.MeanAmplitudeGlycemicExcursions.Should().Be(0, "only the figures the review states are computed");
            figures.Current.Analysis.DataSufficiency.DaysWithData.Should().Be(0);
        }

        figures.Comparison.Metrics.Where(m => m.Metric == PeriodComparisonMetric.Mage && m.ValueA is not null)
            .Should().AllSatisfy(m => m.ValueA.Should().Be(0, "the previous period is analysed on the same figures"));
        return figures;
    }

    private static Func<DateTime, DateTime, IReadOnlyList<SensorGlucose>> Series(
        int current, int previous, int? previousDays = null, int? currentDays = null) =>
        (from, to) => to == To
            ? Readings(currentDays is { } shown ? to.AddDays(-shown) : from, to, current)
            : Readings(previousDays is { } days ? to.AddDays(-days) : from, to, previous);

    private static List<SensorGlucose> Readings(DateTime from, DateTime to, int inRangeOfFour)
    {
        var readings = new List<SensorGlucose>();
        for (var (at, i) = (from, 0); at < to; at += TimeSpan.FromMinutes(30), i++)
            readings.Add(new SensorGlucose { Mgdl = i % 4 < inRangeOfFour ? 120 : 250 + i % 7, Timestamp = at });
        return readings;
    }
}
