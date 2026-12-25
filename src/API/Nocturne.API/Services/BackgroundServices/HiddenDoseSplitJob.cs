using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Once per tenant, splits the stored duplicate groups that hide a second dose the same app sent
/// (<see cref="IDuplicateReconciler.SplitHiddenDosesAsync"/>), a slice at a time: a slice that stops short
/// is due again at once and resumes from where it stopped.
/// </summary>
/// <remarks>
/// A job that returns <see cref="JobOutcome.Done"/> never comes due again for its row, so a wider rule is
/// applied to stored groups by a new <see cref="JobName"/>. One slice at a time per process: a slice walks a
/// tenant's whole history of links.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Splits the stored duplicate groups that hold two doses one app sent (SplitHiddenDosesAsync): links, the group's primary and is_duplicate. It changes no insulin, carbs, time, duration, rate or identity column.")]
internal sealed class HiddenDoseSplitJob : IScheduledJob
{
    internal const string JobName = "duplicate-hidden-dose-split";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) =>
        await run.Services.GetRequiredService<IDuplicateReconciler>().SplitHiddenDosesAsync(run.Cursor, ct) is { } next
            ? JobOutcome.Resume(next, run.StartedAt)
            : JobOutcome.Done;
}
