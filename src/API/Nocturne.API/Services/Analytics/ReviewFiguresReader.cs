using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Analytics;

/// <summary>The figures a person's review states, and the comparison with the period before that gives its change.</summary>
/// <param name="Population">The target group the figures are measured against.</param>
/// <param name="Current">The period's analysis and hourly averages, with only the figures of <see cref="ExtendedAnalysisConfig.GlucoseFiguresOnly"/>.</param>
/// <param name="Comparison">The previous period (A) against the period (B), with no insulin.</param>
/// <param name="PreviousIsReliable">Whether the previous period meets <see cref="StatisticReliability.MeetsReliabilityCriteria"/>.</param>
public sealed record ReviewFigures(
    DiabetesPopulation Population,
    ReportAnalysisResult Current,
    PeriodComparison Comparison,
    bool PreviousIsReliable);

/// <summary>
/// The glucose figures of a person's review: what <see cref="RangeAnalyticsReader.ReadAsync"/> gives for the period and
/// for the period before it, from only the reads those figures need.
/// </summary>
/// <remarks>
/// Every read runs in turn on the one connection the scope holds (<see cref="ScopeConnection"/>), so the scope must
/// come from <see cref="TenantJobScope"/>. The previous period feeds only its time in range and reliability, but both
/// are measured over its readings by the same calculators as the period's, so it reads those readings and no more.
/// Both periods are analysed with <see cref="ExtendedAnalysisConfig.GlucoseFiguresOnly"/>, so only the figures the
/// review states are computed.
/// </remarks>
public sealed class ReviewFiguresReader(
    ScopeConnection scopeConnection,
    IPatientRecordRepository patientRecords,
    ISensorGlucoseRepository sensorGlucoseRepository,
    TenantClockResolver tenantClock,
    RangeAnalyticsReader rangeAnalytics,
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

        var entries = (await RangeAnalyticsReader.ReadGlucoseAsync(sensorGlucoseRepository, fromUtc, toUtc, ct)).ToList();
        var previousEntries = (await RangeAnalyticsReader.ReadGlucoseAsync(sensorGlucoseRepository, previousFromUtc, fromUtc, ct)).ToList();

        var current = new ReportAnalysisResult
        {
            Analysis = rangeAnalytics.Analyse(entries, fromUtc, toUtc, population, clock, figuresOnly: true),
            AveragedStats = statisticsService.CalculateAveragedStats(entries, clock.Zone, population).ToList(),
            TimeZoneUnavailableReason = clock.Reason,
        };
        var previous = new ReportAnalysisResult
        {
            Analysis = rangeAnalytics.Analyse(previousEntries, previousFromUtc, fromUtc, population, clock, figuresOnly: true),
            TimeZoneUnavailableReason = clock.Reason,
        };

        // The review states no insulin figure, so an empty delivery stands in for the read.
        var noInsulin = new InsulinDeliveryStatistics();
        var comparison = PeriodComparisonCalculator.Build(new(previous, noInsulin), new(current, noInsulin), GlucoseUnit.MgDl);
        return new ReviewFigures(population, current, comparison, previous.Analysis.Reliability?.MeetsReliabilityCriteria == true);
    }
}
