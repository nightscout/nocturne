using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// Works out once for each tenant when its stored sites ended, and deletes those of deleted events: the ones stored
/// before a site followed its events were never closed. Each ends when its next change happened.
/// </summary>
/// <remarks>A second run finds every site settled and changes nothing.</remarks>
internal sealed class SettleSitePlacementsJob(ILogger<SettleSitePlacementsJob> logger) : IScheduledJob
{
    internal const string JobName = "settle-site-placements";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var settled = await run.Services.GetRequiredService<ISitePlacementRepository>().SettleAllAsync(ct);
        if (settled > 0)
            logger.LogInformation("Settled {Count} stored sites of tenant {TenantId}", settled, run.RequiredTenant.TenantId);
        return JobOutcome.Done;
    }
}
