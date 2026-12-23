using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Jobs;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Removes refresh tokens that expired longer ago than <see cref="Retention"/>, and the address and
/// user agent of the few that are kept. <c>refresh_tokens</c> is not tenant-scoped, so this is one platform job.
/// </summary>
public class RefreshTokenCleanupJob(ILogger<RefreshTokenCleanupJob> logger) : IScheduledJob
{
    internal const string JobName = "refresh-token-cleanup";

    internal const int BatchSize = 10_000;

    internal static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    internal static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var cutoff = run.StartedAt.UtcDateTime - Retention;
        var tokens = run.Services.GetRequiredService<IFirstPartyTokenRepository>();

        var deleted = await DeleteInBatchesAsync(token => tokens.PruneExpiredAsync(cutoff, BatchSize, token), ct);
        var cleared = await tokens.ClearExpiredClientDetailsAsync(cutoff, ct);

        if (deleted > 0 || cleared > 0)
        {
            logger.LogInformation(
                "Removed {RefreshTokens} expired refresh tokens and cleared the client details of {KeptTokens} kept ones",
                deleted, cleared);
        }

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }

    /// <summary>
    /// Runs <paramref name="deleteBatch"/>, which deletes up to <see cref="BatchSize"/> rows in a
    /// transaction of its own, until a batch comes back short, and returns how many rows went.
    /// </summary>
    internal static async Task<int> DeleteInBatchesAsync(
        Func<CancellationToken, Task<int>> deleteBatch, CancellationToken ct)
    {
        var deleted = 0;
        int batch;
        do
        {
            batch = await deleteBatch(ct);
            deleted += batch;
        }
        while (batch == BatchSize);

        return deleted;
    }
}
