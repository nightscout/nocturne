using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Gives a tenant's new AAPS temp basals the scheduled rate of their pump (<see cref="AapsScheduledRates"/>), every
/// <see cref="TempBasalOriginCorroborationJob.Interval"/>, from the uploads written since the last run and at least
/// <see cref="TempBasalOriginCorroborationJob.SettlingDelay"/> ago.
/// </summary>
/// <remarks>
/// The cursor's <see cref="JobCursor.At"/> is the write time a run has read through. What was stored before the first run
/// is <see cref="AapsScheduledRateBackfillJob"/>'s.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets the empty scheduled_rate of AAPS temp basals from the pump status near their start, and the columns of pump_snapshots derived from their additional_properties. Rate, duration, insulin, the identity columns and sys_updated_at are untouched, and nothing is sent again.")]
internal sealed class AapsScheduledRateJob(ILogger<AapsScheduledRateJob> logger) : IScheduledJob
{
    internal const string JobName = "aaps-scheduled-rate";

    /// <summary>How far back a tenant's first run looks for uploads, past any an older version stored while this one started.</summary>
    internal static readonly TimeSpan FirstLookback = TimeSpan.FromDays(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var through = run.StartedAt - TempBasalOriginCorroborationJob.SettlingDelay;
        var after = run.Cursor?.At ?? through - FirstLookback;

        var written = 0;
        try
        {
            await using var db = await run.Services.GetRequiredService<INocturneDbContextFactory>().CreateAsync(ct);
            await AapsScheduledRates.FillAroundWritesAsync(
                db, tenantId, after.UtcDateTime, through.UtcDateTime, page => written += page,
                TenantSweepPaging.PageSize, TenantSweepPaging.PauseAfterWrite, TenantSweepPaging.PauseAfterRead, ct);
        }
        finally
        {
            await AnnounceAsync(run, written, logger);
        }

        // A clock set back must not read again what a run has read through
        return JobOutcome.Resume(
            new JobCursor(At: through > after ? through : after), run.StartedAt + TempBasalOriginCorroborationJob.Interval);
    }

    /// <summary>
    /// Tells the tenant's readers that scheduled rates were filled, and drops its cached statistics. A run calls it also
    /// when it fails or is stopped, since the pages before that are stored and the next run finds nothing to write there.
    /// </summary>
    internal static async Task AnnounceAsync(JobRun run, int written, ILogger logger)
    {
        if (written == 0)
            return;

        await run.Services.GetRequiredService<IRecordChangePublisher>().PublishWrittenAsync([typeof(TempBasal)]);
        await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.Statistics, CancellationToken.None);
        logger.LogInformation(
            "Gave {Written} AAPS temp basal(s) of tenant {TenantId} the scheduled rate of the pump", written, run.RequiredTenant.TenantId);
    }
}
