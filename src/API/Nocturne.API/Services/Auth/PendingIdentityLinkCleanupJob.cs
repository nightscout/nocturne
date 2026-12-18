using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Removes identity offers that expired before a sign-in redeemed them. An expired offer is refused
/// before it is read, so this only keeps the table from growing. The table is not tenant-scoped
/// (see <see cref="Nocturne.Infrastructure.Data.Entities.PendingIdentityLinkEntity"/>), so this is
/// one platform job.
/// </summary>
public class PendingIdentityLinkCleanupJob(ILogger<PendingIdentityLinkCleanupJob> logger) : IScheduledJob
{
    internal const string JobName = "pending-identity-link-cleanup";

    internal const int BatchSize = 10_000;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var cutoff = run.StartedAt.UtcDateTime - OAuthCodeCleanupJob.RetentionBuffer;
        var links = run.Services.GetRequiredService<IPendingIdentityLinkRepository>();

        var deleted = 0;
        int batch;
        do
        {
            batch = await links.DeleteExpiredAsync(cutoff, BatchSize, ct);
            deleted += batch;
        }
        while (batch == BatchSize);

        if (deleted > 0)
            logger.LogInformation("Removed {PendingIdentityLinks} expired identity offers", deleted);

        return JobOutcome.Resume(null, run.StartedAt + OAuthCodeCleanupJob.Interval);
    }
}
