using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Once per tenant, merges the stored boluses and temp basals that two sources reported one pump step apart, and the
/// stored boluses and carbs that Tidepool holds several times, that were left as records of their own
/// (<see cref="IDuplicateReconciler.MergeStoredDosesAsync"/>), a slice at a time.
/// </summary>
/// <remarks>
/// A job that returns <see cref="JobOutcome.Done"/> never comes due again for its row, so a later change to what counts
/// as one dose is applied to stored doses by a new <see cref="JobName"/>.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Merges stored duplicate groups of boluses, temp basals and carb intakes (MergeStoredDosesAsync): links, is_duplicate and the group's primary. It changes no insulin, carbs, time, duration, rate or identity column of a record row.")]
internal sealed class StoredDoseMergeJob : IScheduledJob
{
    internal const string JobName = "duplicate-stored-dose-merge-v3";

    /// <summary>From the start of one slice to the next, longer than a slice.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>How often a slice fails in a row before the step it fails on is passed over, so that one cannot stop the walk.</summary>
    internal const int SkipAfterFailures = 3;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) =>
        await run.Services.GetRequiredService<IDuplicateReconciler>()
            .MergeStoredDosesAsync(run.Cursor, skipFailingSteps: run.Attempts >= SkipAfterFailures, ct) is { } next
            ? JobOutcome.Resume(next, run.StartedAt + Interval)
            : JobOutcome.Done;
}
