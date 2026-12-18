using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// The glucose figures a person's review states, as <see cref="RangeAnalyticsReader.ReadAsync"/> and
/// <see cref="PeriodComparisonCalculator"/> give them for the same readings: each figure is null where the period has no
/// readings. <see cref="TimeInRange"/> holds the bands unrounded; <see cref="Gmi"/>, <see cref="CoefficientOfVariation"/>,
/// <see cref="Gri"/>, <see cref="CgmActivePercent"/>, <see cref="PreviousTimeInRange"/> and <see cref="TimeInRangeChange"/>
/// are rounded to the place <see cref="PeriodComparisonCalculator"/> states them at.
/// </summary>
/// <param name="Population">The target group the figures are measured against.</param>
/// <param name="TimeInRange">The period's time in each band.</param>
/// <param name="Gmi">The period's glucose management indicator, as <see cref="PeriodComparisonMetric.Gmi"/> states it.</param>
/// <param name="CoefficientOfVariation">The period's coefficient of variation, as <see cref="PeriodComparisonMetric.Cv"/> states it.</param>
/// <param name="Gri">The period's glycemia risk index, as <see cref="PeriodComparisonMetric.Gri"/> states it.</param>
/// <param name="CgmActivePercent">The share of the period the sensor delivered readings, as <see cref="PeriodComparisonMetric.CgmActivePercent"/> states it.</param>
/// <param name="Reliability">Whether the period holds enough days of readings.</param>
/// <param name="HourlyStats">The period's readings by hour of the day.</param>
/// <param name="PreviousTimeInRange">The previous period's time in the target range, as <see cref="PeriodComparisonMetric.TirTarget"/> states it.</param>
/// <param name="PreviousReliability">Whether the previous period holds enough days of readings.</param>
/// <param name="TimeInRangeChange">
/// The period's time in the target range less the previous period's, in points, as
/// <see cref="PeriodComparisonCalculator"/> rounds it; null when the previous period is not reliable.
/// </param>
public sealed record ReviewFigures(
    DiabetesPopulation Population,
    TimeInRangePercentages? TimeInRange,
    double? Gmi,
    double? CoefficientOfVariation,
    double? Gri,
    double? CgmActivePercent,
    StatisticReliability? Reliability,
    IReadOnlyList<AveragedStats> HourlyStats,
    double? PreviousTimeInRange,
    StatisticReliability? PreviousReliability,
    double? TimeInRangeChange);

/// <summary>
/// The glucose figures of a person's review: <see cref="ReviewFigures"/> of the period and the period before it, from
/// only the reads those figures need. The one computation of them, for the review and for any flag fact on the same
/// figures, so the two cannot disagree.
/// </summary>
/// <remarks>
/// Every read runs in turn on the one connection the scope holds (<see cref="ScopeConnection"/>), so the scope must
/// come from <see cref="TenantJobScope"/>. The previous period feeds only its time in range and reliability, but both
/// are measured over its readings by the same calculators as the period's, so it reads those readings and no more.
/// Both periods' readings come from one read and are split at the period's start as the database compares it
/// (<see cref="NocturneDbContext.AtStoredPrecision"/>). Each window holds both its bounds, as
/// <see cref="RangeAnalyticsReader.ReadGlucoseAsync"/> reads it, so a reading at that start counts in both periods.
/// Both periods are analysed by <see cref="IStatisticsService.AnalyzeGlucoseFigures"/>, which computes only these figures.
/// </remarks>
public sealed class ReviewFiguresReader(
    ScopeConnection scopeConnection,
    IPatientRecordRepository patientRecords,
    ISensorGlucoseRepository sensorGlucoseRepository,
    TenantClockResolver tenantClock,
    IStatisticsService statisticsService)
{
    public async Task<ReviewFigures> ReadAsync(DateTime from, DateTime to, DateTime previousFrom, CancellationToken ct)
    {
        var fromUtc = from.AsUtc();
        var toUtc = to.AsUtc();
        var previousFromUtc = previousFrom.AsUtc();

        await using var held = await scopeConnection.HoldConnectionAsync(ct);

        var population = await patientRecords.GetTargetPopulationAsync(ct);
        var clock = await tenantClock.ResolveAsync(ct);

        var readings = (await RangeAnalyticsReader.ReadGlucoseAsync(sensorGlucoseRepository, previousFromUtc, toUtc, ct)).ToList();
        var split = NocturneDbContext.AtStoredPrecision(fromUtc);
        var entries = readings.Where(r => r.Timestamp >= split).ToList();
        var previousEntries = readings.Where(r => r.Timestamp <= split).ToList();

        var current = Analyse(entries, fromUtc, toUtc, population, clock);
        current.AveragedStats = statisticsService.CalculateAveragedStats(entries, clock.Zone, population).ToList();
        var previous = Analyse(previousEntries, previousFromUtc, fromUtc, population, clock);

        // The review states no insulin figure, so an empty delivery stands in for the read.
        var noInsulin = new InsulinDeliveryStatistics();
        var comparison = PeriodComparisonCalculator.Build(new(previous, noInsulin), new(current, noInsulin), GlucoseUnit.MgDl);

        double? Figure(PeriodComparisonMetric metric) => PeriodComparisonCalculator.Value(new(current, noInsulin), metric, GlucoseUnit.MgDl);

        var previousReliability = previous.Analysis.Reliability;
        return new ReviewFigures(
            population,
            comparison.PeriodB.TimeInRange,
            Figure(PeriodComparisonMetric.Gmi),
            Figure(PeriodComparisonMetric.Cv),
            Figure(PeriodComparisonMetric.Gri),
            Figure(PeriodComparisonMetric.CgmActivePercent),
            current.Analysis.Reliability,
            current.AveragedStats.ToList(),
            PeriodComparisonCalculator.Value(new(previous, noInsulin), PeriodComparisonMetric.TirTarget, GlucoseUnit.MgDl),
            previousReliability,
            previousReliability?.MeetsReliabilityCriteria == true
                ? comparison.Metrics.Single(m => m.Metric == PeriodComparisonMetric.TirTarget).Delta
                : null);
    }

    private ReportAnalysisResult Analyse(
        List<SensorGlucose> entries, DateTime startUtc, DateTime endUtc, DiabetesPopulation population, TenantClock clock) =>
        new()
        {
            Analysis = statisticsService.AnalyzeGlucoseFigures(
                entries, StatisticsService.WindowDays(startUtc, endUtc), startUtc, endUtc, population, clock.Zone),
        };
}
