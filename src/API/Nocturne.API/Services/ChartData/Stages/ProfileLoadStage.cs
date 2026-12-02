using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.ChartData.Stages;

/// <summary>
/// Chart data pipeline stage that loads profile data and derives the configuration values
/// used by all subsequent stages: timezone, glucose thresholds, and default basal rate.
/// </summary>
/// <remarks>
/// Thresholds are built by <see cref="ChartThresholdsBuilder"/>. The default basal rate is null where no
/// schedule is in force (<see cref="IBasalSegmentService"/>).
/// </remarks>
/// <seealso cref="IChartDataStage"/>
/// <seealso cref="ChartDataContext"/>
internal sealed class ProfileLoadStage(
    ITherapySettingsResolver therapySettingsResolver,
    ITargetRangeResolver targetRangeResolver,
    IBasalRateResolver basalRateResolver,
    TenantClockResolver tenantClock,
    ILogger<ProfileLoadStage> logger
) : IChartDataStage
{
    public async Task<ChartDataContext> ExecuteAsync(ChartDataContext context, CancellationToken cancellationToken)
    {
        var hasData = await therapySettingsResolver.HasDataAsync(cancellationToken);

        ChartThresholdsDto thresholds;

        if (hasData)
        {
            thresholds = await ChartThresholdsBuilder.BuildAsync(
                targetRangeResolver, hasProfile: true, context.EndTime, cancellationToken);

            logger.LogDebug("Loaded profile data from V4 resolvers");
        }
        else
        {
            thresholds = await ChartThresholdsBuilder.BuildAsync(
                targetRangeResolver, hasProfile: false, context.EndTime, cancellationToken);
        }

        var defaultBasalRate = await basalRateResolver.GetBasalRateAsync(context.EndTime, ct: cancellationToken);

        var clock = await tenantClock.ResolveAsync(cancellationToken);

        return context with
        {
            Zone = clock.Zone,
            Thresholds = thresholds,
            DefaultBasalRate = defaultBasalRate,
        };
    }
}
