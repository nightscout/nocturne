using Nocturne.API.Services.Alerts;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Rebuilds a tenant's pump suspensions (<see cref="PumpModeSpanRefold"/>) from the first
/// <see cref="CutShortPumpModeSpan"/>, stored before the store let a span ending at its own start end
/// nothing, on.
/// </summary>
/// <remarks>The first run finds the window; the runs after it are <see cref="PumpModeSpanRefold.RunAsync"/>.</remarks>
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

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        if (run.Cursor is { Page: { } startMinute } cursor)
            return await PumpModeSpanRefold.RunAsync(
                run, startMinute, cursor.At, PumpFoldSpans.Suspensions, moveEndsWithStarts: false, inputsPerRun, logger, ct);

        var store = run.Services.GetRequiredService<IStateSpanRepository>();
        var first = await store.GetFirstCutShortPumpSuspensionAsync(AheadBy, ct);
        if (first is null)
            return JobOutcome.Done;

        var start = await PumpModeSpanRefold.WindowStartAsync(
            store, run.Services.GetRequiredService<IDeviceStatusService>(), first.Start, PumpFoldSpans.Suspensions, ct);
        return JobOutcome.Resume(new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(start)), run.StartedAt);
    }
}
