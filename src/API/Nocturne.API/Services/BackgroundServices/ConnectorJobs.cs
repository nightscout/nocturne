using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>The connector pollers among the scheduled jobs.</summary>
internal static class ConnectorJobs
{
    /// <summary>The concurrency group every connector poller shares.</summary>
    public const string ConcurrencyGroup = "connectors";

    /// <summary>The names of the connector pollers in <paramref name="jobs"/>.</summary>
    public static IReadOnlyList<string> NamesIn(IEnumerable<IScheduledJob> jobs) =>
        jobs.Where(j => j.ConcurrencyGroup == ConcurrencyGroup).Select(j => j.Name).ToList();
}
