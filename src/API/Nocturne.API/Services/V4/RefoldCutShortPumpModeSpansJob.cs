using Nocturne.API.Services.Alerts;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump suspensions (<see cref="PumpModeSpanRefold"/>) from the first
/// <see cref="CutShortPumpModeSpan"/>, stored before the store let a span ending at its own start end
/// nothing, on.
/// </summary>
internal sealed class RefoldCutShortPumpModeSpansJob(
    ILogger<RefoldCutShortPumpModeSpansJob> logger, int inputsPerRun = RefoldCutShortPumpModeSpansJob.InputsPerRun)
    : IScheduledJob
{
    internal const string JobName = "refold-cut-short-pump-mode-spans";

    internal const int InputsPerRun = 10_000;

    /// <inheritdoc cref="PumpModeSpanRefold.ResetDone"/>
    internal static readonly DateTimeOffset ResetDone = PumpModeSpanRefold.ResetDone;

    /// <summary>
    /// How far past its arrival a span starts to be dated ahead, as <see cref="AlertReadings.AheadOfArrival"/>
    /// judges it; the store's query states that rule in SQL.
    /// </summary>
    private static TimeSpan AheadBy => RustAlertEngine.ClockTolerance();

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="PumpModeSpanRefold.MaxConcurrency"/>
    public int MaxConcurrency => PumpModeSpanRefold.MaxConcurrency;

    public string ConcurrencyGroup => PumpModeSpanRefold.ConcurrencyGroup;

    public Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) =>
        PumpModeSpanRefold.RebuildSuspensionsFromAsync(
            run, async (store, token) => (await store.GetFirstCutShortPumpSuspensionAsync(AheadBy, token))?.Start,
            waitFor: [], inputsPerRun, logger, ct);
}
