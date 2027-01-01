using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Analytics;

/// <inheritdoc cref="IExtendedBolusSchedule"/>
/// <remarks>
/// Row level security hides the schedule and the overrides from a share, so its read runs in a scope that reads as no one.
/// </remarks>
internal sealed class ExtendedBolusSchedule(
    IBasalSegmentService basalSegments,
    IStateSpanRepository stateSpans,
    ICategoryReadContext reader,
    ITenantAccessor tenants,
    IServiceProvider services) : IExtendedBolusSchedule
{
    private const string ShareActor = "share:extended-bolus";

    public async Task<IReadOnlyDictionary<long, double>> RatesAtAsync(IReadOnlyCollection<long> starts, CancellationToken ct)
    {
        if (starts.Count == 0)
            return new Dictionary<long, double>();

        if (reader.IsShare)
        {
            await using var scope = TenantJobScope.Open(services, tenants.Context, ShareActor);
            return await scope.ServiceProvider.GetRequiredService<IExtendedBolusSchedule>().RatesAtAsync(starts, ct);
        }

        var (from, to) = (starts.Min(), starts.Max() + 1);
        var scheduled = new ScheduledBasal(
            await basalSegments.GetSegmentsAsync(from, to, ct).ToListAsync(ct),
            await ScheduledBasal.OverridesAsync(stateSpans, from, to, ct));
        return starts.Distinct()
            .Select(at => (At: at, Rate: scheduled.At(at)))
            .Where(r => r.Rate is not null)
            .ToDictionary(r => r.At, r => r.Rate!.Value);
    }
}
