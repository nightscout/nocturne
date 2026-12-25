using Nocturne.API.Services.Database;
using Nocturne.API.Services.Jobs;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Finishes <see cref="LegacyIdCaseBackfillJob"/> and <see cref="LegacyIdCaseProfileBackfillJob"/> for every tenant
/// before the API serves. Every lookup asks for the lower-case form of a uuid alone, so a row left in another case would
/// not be found, and the dose or meal it holds would be stored a second time when its uploader sends it again.
/// </summary>
/// <remarks>
/// An install can come here straight from a release that had neither job, or that a person updated before they were done.
/// One whose jobs are done costs two reads of the ledger. The rewrite resumes at the window it reached, so a start that a
/// health check or a person ends loses nothing. No older version writes beside it: every release that stored a uuid in
/// another case is older than a migration declared <see cref="Nocturne.Infrastructure.Data.NotOverlapSafeAttribute"/>,
/// so an update stops it first.
/// </remarks>
internal static class LegacyIdCaseStartupPass
{
    /// <exception cref="InvalidOperationException">A tenant's rows could not be rewritten.</exception>
    public static Task RunAsync(IServiceProvider services, CancellationToken ct) =>
        RunAsync(ActivatorUtilities.CreateInstance<JobScheduler>(services), ct);

    internal static async Task RunAsync(JobScheduler scheduler, CancellationToken ct)
    {
        var unfinished = await scheduler.FinishAsync(
            [LegacyIdCaseBackfillJob.JobName, LegacyIdCaseProfileBackfillJob.JobName], ct);
        if (unfinished.Count == 0)
            return;

        var tenants = unfinished.Select(row => row.TenantId).Distinct().ToList();
        throw new InvalidOperationException(
            $"The record ids of {tenants.Count} tenant(s) ({DatabaseStartup.TenantIds(tenants)}) are not all in the form this build " +
            "looks them up by, and records sent again would be stored twice. The warnings above give the cause. Start again to go on " +
            "from where it stopped.");
    }
}
