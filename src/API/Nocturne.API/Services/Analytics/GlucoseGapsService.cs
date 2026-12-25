using Nocturne.API.Services.Alerts;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Analytics;

namespace Nocturne.API.Services.Analytics;

/// <summary>Reads every copy of a period's glucose and its connection for <see cref="GlucoseGapsCalculator"/>.</summary>
public sealed class GlucoseGapsService(ISensorGlucoseRepository glucose, ImportedHistory importedHistory, TimeProvider time)
{
    public async Task<GlucoseGapsReport> GetAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        var arrivals = await glucose.GetArrivalsAsync(from, to, ct);
        var connections = await importedHistory.ConnectionsOfAsync([.. arrivals.Select(a => a.Reading)], ct);
        return GlucoseGapsCalculator.Build([.. arrivals.Zip(connections)], from, to, time.GetUtcNow().UtcDateTime);
    }
}
