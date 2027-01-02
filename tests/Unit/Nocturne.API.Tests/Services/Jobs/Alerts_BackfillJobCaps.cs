// Target project: tests/Unit/Nocturne.API.Tests/Nocturne.API.Tests.csproj (drop in Services/Jobs/). Filter: FullyQualifiedName~BackfillJobCapTests
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;
using Xunit;

namespace Nocturne.API.Tests.Services.Jobs;

/// <summary>
/// A paged per-tenant backfill resumes at the time its last run started, so it is due before every recurring row
/// (PumpModeSpanRefold.MaxConcurrency). One with no cap takes every slot the alert sweep needs.
/// </summary>
public class BackfillJobCapTests
{
    public static TheoryData<string> Names => [.. Jobs().Select(j => j.Name)];

    private static IReadOnlyList<IScheduledJob> Jobs() =>
    [
        new ApsSnapshotCurvesJob(NullLogger<ApsSnapshotCurvesJob>.Instance),
        new AapsScheduledRateBackfillJob(NullLogger<AapsScheduledRateBackfillJob>.Instance),
        new AapsIcfgInsulinRepairJob(NullLogger<AapsIcfgInsulinRepairJob>.Instance),
        new AidConfigurationBackfillJob(NullLogger<AidConfigurationBackfillJob>.Instance),
    ];

    [Theory]
    [MemberData(nameof(Names))]
    public void A_backfill_that_resumes_at_once_leaves_slots_to_the_alert_sweep(string name) =>
        Jobs().Single(j => j.Name == name).MaxConcurrency.Should().BeLessThan(JobSchedulerOptions.DefaultParallelism);
}
