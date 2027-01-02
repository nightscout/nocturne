using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Services.Uploads;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Jobs;
using Xunit;

namespace Nocturne.API.Tests.Services.Jobs;

public class BackfillJobsTests
{
    /// <summary>A cap for each job alone would add up to every slot.</summary>
    [Fact]
    public void The_backfills_share_one_cap_that_leaves_slots_to_the_alert_sweep()
    {
        IScheduledJob[] jobs =
        [
            new ApsSnapshotCurvesJob(NullLogger<ApsSnapshotCurvesJob>.Instance),
            new AapsScheduledRateBackfillJob(NullLogger<AapsScheduledRateBackfillJob>.Instance),
            new AapsIcfgInsulinRepairJob(NullLogger<AapsIcfgInsulinRepairJob>.Instance),
            new AidConfigurationBackfillJob(NullLogger<AidConfigurationBackfillJob>.Instance),
            new RestoreCutTreatmentOverridesJob(NullLogger<RestoreCutTreatmentOverridesJob>.Instance),
            new RemoveStoredCredentialsJob(null!, NullLogger<RemoveStoredCredentialsJob>.Instance),
            new RefoldOverlappingPumpSuspensionsJob(NullLogger<RefoldOverlappingPumpSuspensionsJob>.Instance),
        ];

        jobs.Select(job => (job.ConcurrencyGroup, job.MaxConcurrency)).Distinct()
            .Should().Equal((BackfillJobs.ConcurrencyGroup, BackfillJobs.MaxConcurrency));
        (BackfillJobs.MaxConcurrency + ConnectorCap).Should().BeLessThan(JobSchedulerOptions.DefaultParallelism);
    }

    /// <summary><see cref="ConnectorBackgroundService{TConfig}.MaxConcurrency"/>.</summary>
    private const int ConnectorCap = 8;
}
