using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Jobs;

/// <summary>
/// The jobs that walk each tenant's history a part per run, and whose row is due again as the run ends
/// (<see cref="IScheduledJob.ConcurrencyGroup"/>).
/// </summary>
internal static class BackfillJobs
{
    public const string ConcurrencyGroup = "backfills";

    /// <summary>
    /// The most runs of <see cref="ConcurrencyGroup"/> one process holds at once. A row that is due again as its run
    /// ends is due before the rows of the recurring jobs, and the claim takes the longest due first: uncapped, the
    /// tenants in the middle of a backfill would hold every slot the connectors and the alert sweep need.
    /// </summary>
    public const int MaxConcurrency = 2;
}
