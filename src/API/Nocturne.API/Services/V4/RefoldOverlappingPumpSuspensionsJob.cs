using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump suspensions (<see cref="PumpModeSpanRefold"/>) from the first
/// <see cref="OverlappingPumpSuspension"/>, stored before the folds kept late data from overlapping a
/// suspension, on.
/// </summary>
internal sealed class RefoldOverlappingPumpSuspensionsJob(
    ILogger<RefoldOverlappingPumpSuspensionsJob> logger, int inputsPerRun = RefoldOverlappingPumpSuspensionsJob.InputsPerRun)
    : IScheduledJob
{
    internal const string JobName = "refold-overlapping-pump-suspensions";

    internal const int InputsPerRun = 10_000;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="PumpModeSpanRefold.MaxConcurrency"/>
    public int MaxConcurrency => PumpModeSpanRefold.MaxConcurrency;

    public string ConcurrencyGroup => PumpModeSpanRefold.ConcurrencyGroup;

    /// <summary>The rebuilds this one waits for (<see cref="PumpModeSpanRefold.WaitForAsync"/>).</summary>
    internal static readonly string[] WaitsFor = [RefoldCutShortPumpModeSpansJob.JobName, RefoldCareLinkPumpClockSpansJob.JobName];

    public Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) =>
        PumpModeSpanRefold.RebuildSuspensionsFromAsync(
            run, async (store, token) => (await store.GetFirstOverlappingPumpSuspensionAsync(token))?.Start,
            WaitsFor, inputsPerRun, logger, ct);
}
