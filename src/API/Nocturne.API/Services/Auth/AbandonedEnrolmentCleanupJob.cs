using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Removes the accounts that enrolments nobody finished left behind: the options step of an invite, a
/// creation link or an access request creates one before the browser makes the passkey
/// (<see cref="PasskeyEnrolment.BeginAsync"/>). <c>subjects</c> is not tenant-scoped, so this is one
/// platform job.
/// </summary>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Deletes only subjects rows that no record names. The guard reads the subject's notes column as the notes table, hence the declaration.")]
public class AbandonedEnrolmentCleanupJob(ILogger<AbandonedEnrolmentCleanupJob> logger) : IScheduledJob
{
    internal const string JobName = "abandoned-enrolment-cleanup";

    /// <summary>
    /// How long an unfinished enrolment is kept. A ceremony's challenge lives minutes and each start
    /// creates an account of its own, so none this old can still be finished.
    /// </summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    internal static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    internal const int BatchSize = 100;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var deleted = await run.Services.GetRequiredService<ISubjectRepository>()
            .DeleteAbandonedEnrolmentsAsync(run.StartedAt.UtcDateTime - Retention, BatchSize, ct);

        if (deleted > 0)
            logger.LogInformation("Removed {Subjects} accounts of unfinished enrolments", deleted);

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }
}
