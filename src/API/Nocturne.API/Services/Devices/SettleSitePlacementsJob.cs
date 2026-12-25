using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// Works out once for each tenant when its stored sites ended, and deletes those of deleted events: the ones stored
/// before a site followed its events were never closed. Each ends when its next change happened.
/// </summary>
/// <remarks>A second run finds every site settled and changes nothing.</remarks>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Writes only site_placements, a table write-back does not send by itself: when a site ended, which event it belongs to and whether it is deleted. A site that a change event takes over is served with that event from then on, but the pass changes no column of a device event, bolus or injection, but the update stamp of an event that a duplicate gave its site to.")]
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
