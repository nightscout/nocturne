using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.TestDoubles;

internal static class EnrichOneInstant
{
    /// <summary>Enriches one instant, whose sensor reports the enricher reads itself.</summary>
    public static Task<SensorContext> EnrichAsOfAsync(
        this ISensorContextEnricher enricher, SensorContext baseContext, IEnumerable<AlertRuleSnapshot> rules,
        DateTime asOf, CancellationToken ct) =>
        enricher.EnrichAsOfAsync(baseContext, rules, asOf, sensorReports: null, ct);
}
