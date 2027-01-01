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
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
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

    [Fact]
    public async Task The_figures_equal_the_full_read_of_both_periods_when_the_previous_period_is_reliable()
    {
        var read = await AssertSameFiguresAsync(Series(current: 3, previous: 1));

        read.PreviousIsReliable.Should().BeTrue();
        read.Figures.TimeInRangeChange.Should().NotBeNull();
    }

    [Fact]
    public async Task The_figures_equal_the_full_read_when_the_previous_period_is_not_reliable()
    {
        var figures = await AssertSameFiguresAsync(Series(current: 3, previous: 1, previousDays: 2));

        figures.PreviousIsReliable.Should().BeFalse();
        figures.Figures.TimeInRangeChange.Should().BeNull();
    }

    [Fact]
    public async Task The_figures_equal_the_full_read_when_the_previous_period_has_no_data()
    {
        var figures = await AssertSameFiguresAsync(Series(current: 3, previous: 1, previousDays: 0));

        figures.PreviousIsReliable.Should().BeFalse();
        figures.Figures.PreviousTimeInRange.Should().BeNull();
        figures.Figures.TimeInRangeChange.Should().BeNull();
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

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task A_reading_at_the_start_of_the_period_counts_in_both_periods(int ticksPastTheMicrosecond)
    {
        var read = await AssertSameFiguresAsync(
            [new SensorGlucose { Mgdl = 120, Timestamp = From }], from: From.AddTicks(ticksPastTheMicrosecond));

        read.Figures.TimeInRange.Should().NotBeNull();
        read.Figures.PreviousTimeInRange.Should().NotBeNull();
    }

    private static async Task<(ReviewFigures Figures, bool PreviousIsReliable)> AssertSameFiguresAsync(
        IReadOnlyList<SensorGlucose> series,
        DiabetesPopulation population = TargetGroups.Default,
        DateTime? from = null)
    {
        var periodStart = from ?? From;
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
                Task.FromResult<IEnumerable<SensorGlucose>>(
                    series.Where(r => r.Timestamp >= NocturneDbContext.AtStoredPrecision(from!.Value)
                        && r.Timestamp <= NocturneDbContext.AtStoredPrecision(to!.Value)).ToList()));
        glucose
            .Setup(r => r.CountByPatientDeviceAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var records = new Mock<IPatientRecordRepository>();
        records.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>())).ReturnsAsync(population);

        using var database = TestDbContextFactory.CreateSqliteSharedCache();
        var services = new ServiceCollection();
        services.AddScoped<ScopeConnection>();
        services.AddScoped<INocturneDbContextFactory>(_ =>
            new TenantOverviewTestKit.ScopeContextFactory(database.Options, () => Guid.NewGuid()));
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
            Mock.Of<ITargetRangeResolver>(),
            new InsulinDeliveryReader(
                Mock.Of<IBolusRepository>(),
                Mock.Of<ICarbIntakeRepository>(),
                Mock.Of<ITempBasalRepository>(),
                Mock.Of<IBasalInjectionRepository>(),
                MockStateSpans.Empty().Object,
                Mock.Of<IPumpSnapshotRepository>(),
                MockBasalSegments.None().Object, ExtendedBolusSchedules.Of(MockBasalSegments.None().Object),
                statistics,
                new CategoryReadContext(),
                TimeProvider.System),
            NullLogger<RangeAnalyticsReader>.Instance);
        var lean = new ReviewFiguresReader(
            provider.GetRequiredService<ScopeConnection>(), records.Object, glucose.Object, clock, statistics);

        var figures = await lean.ReadAsync(periodStart, To, PreviousFrom, CancellationToken.None);

        var current = await range.ReadAsync(periodStart, To, population, patientDeviceId: null, CancellationToken.None);
        var previous = await range.ReadAsync(PreviousFrom, periodStart, population, patientDeviceId: null, CancellationToken.None);
        var noInsulin = new InsulinDeliveryStatistics();
        var expected = PeriodComparisonCalculator.Build(new(previous, noInsulin), new(current, noInsulin), GlucoseUnit.MgDl);

        PeriodComparisonCalculator.PeriodFigures Of(ReportAnalysisResult read) => new(read, noInsulin);
        double? Expected(PeriodComparisonMetric metric) =>
            PeriodComparisonCalculator.Value(Of(current), metric, GlucoseUnit.MgDl);

        figures.Population.Should().Be(population);
        figures.TimeInRange.Should().BeEquivalentTo(expected.PeriodB.TimeInRange);
        figures.Gmi.Should().Be(Expected(PeriodComparisonMetric.Gmi));
        figures.CoefficientOfVariation.Should().Be(Expected(PeriodComparisonMetric.Cv));
        figures.Gri.Should().Be(Expected(PeriodComparisonMetric.Gri));
        figures.CgmActivePercent.Should().Be(Expected(PeriodComparisonMetric.CgmActivePercent));
        figures.Reliability.Should().BeEquivalentTo(current.Analysis.Reliability);
        figures.HourlyStats.Should().BeEquivalentTo(current.AveragedStats);
        figures.PreviousTimeInRange.Should().Be(
            PeriodComparisonCalculator.Value(Of(previous), PeriodComparisonMetric.TirTarget, GlucoseUnit.MgDl));
        figures.PreviousReliability.Should().BeEquivalentTo(previous.Analysis.Reliability);
        var previousIsReliable = previous.Analysis.Reliability?.MeetsReliabilityCriteria == true;
        figures.TimeInRangeChange.Should().Be(
            previousIsReliable ? expected.Metrics.Single(m => m.Metric == PeriodComparisonMetric.TirTarget).Delta : null);
        return (figures, previousIsReliable);
    }

    private static IReadOnlyList<SensorGlucose> Series(
        int current, int previous, int? previousDays = null, int? currentDays = null) =>
    [
        .. Readings(previousDays is { } days ? From.AddDays(-days) : PreviousFrom, From, previous),
        // Off the boundary, which A_reading_at_the_start_of_the_period_counts_in_both_periods covers alone.
        .. Readings(currentDays is { } shown ? To.AddDays(-shown) : From.AddMinutes(5), To, current),
    ];

    private static List<SensorGlucose> Readings(DateTime from, DateTime to, int inRangeOfFour)
    {
        var readings = new List<SensorGlucose>();
        for (var (at, i) = (from, 0); at < to; at += TimeSpan.FromMinutes(30), i++)
            readings.Add(new SensorGlucose { Mgdl = i % 4 < inRangeOfFour ? 120 : 250 + i % 7, Timestamp = at });
        return readings;
    }
}
