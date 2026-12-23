using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Removes a tenant's OAuth refresh tokens that expired longer ago than
/// <see cref="RefreshTokenCleanupJob.Retention"/>. <c>oauth_refresh_tokens</c> is tenant-scoped, so this
/// runs per tenant, apart from <see cref="RefreshTokenCleanupJob"/>, whose schedule and batches it shares.
/// </summary>
public class OAuthRefreshTokenCleanupJob(ILogger<OAuthRefreshTokenCleanupJob> logger) : IScheduledJob
{
    internal const string JobName = "oauth-refresh-token-cleanup";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var cutoff = run.StartedAt.UtcDateTime - RefreshTokenCleanupJob.Retention;
        var tokens = run.Services.GetRequiredService<IOAuthTokenRepository>();

        var deleted = await RefreshTokenCleanupJob.DeleteInBatchesAsync(
            token => tokens.DeleteExpiredRefreshTokensAsync(tenantId, cutoff, RefreshTokenCleanupJob.BatchSize, token), ct);

        if (deleted > 0)
        {
            logger.LogInformation(
                "Removed {RefreshTokens} expired OAuth refresh tokens for tenant {TenantId}", deleted, tenantId);
        }

        return JobOutcome.Resume(null, run.StartedAt + RefreshTokenCleanupJob.Interval);
    }
}
