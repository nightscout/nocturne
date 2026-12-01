using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Corrects the pump clocks the CareLink connector stored as CareLink sends them
/// (<see cref="IDeviceStatusService.CorrectCareLinkClocksAsync"/>), then rebuilds the tenant's suspensions
/// and loop-mode spans (<see cref="PumpModeSpanRefold"/>) from the first snapshot it corrects on. The folds
/// start those spans at the pump clock, so each was off by the pump's offset.
/// </summary>
/// <remarks>
/// <para>The first run finds the first misdated snapshot and the window. The window starts no later than
/// the earliest the spans of that snapshot can start, its clock read as it was stored, and an hour earlier
/// for a change of offset after it, so a span before the window that a misdated transition ended is in it.
/// The runs after correct <see cref="ClocksPerRun"/> snapshots each, by row id, which the cursor holds
/// (<see cref="JobCursor.Id"/>, <see cref="Guid.Empty"/> before the first); the rest is
/// <see cref="PumpModeSpanRefold.RunAsync"/>. A corrected clock names the instant the snapshot is dated,
/// so a run again finds nothing to correct.</para>
/// <para>It does not start while <see cref="RefoldCutShortPumpModeSpansJob"/> has still to run for the tenant:
/// both reset and fold the suspensions, and one's reset between the other's reset and folds would delete the
/// rows those folds wrote. That job never comes due again once finished, so this one, started, runs alone.</para>
/// </remarks>
internal sealed class RefoldCareLinkPumpClockSpansJob(
    ILogger<RefoldCareLinkPumpClockSpansJob> logger,
    int inputsPerRun = RefoldCareLinkPumpClockSpansJob.InputsPerRun,
    int clocksPerRun = RefoldCareLinkPumpClockSpansJob.ClocksPerRun)
    : IScheduledJob
{
    internal const string JobName = "refold-carelink-pump-clock-spans";

    internal const int InputsPerRun = 10_000;

    internal const int ClocksPerRun = 2_000;

    /// <summary>How long a run that finds <see cref="RefoldCutShortPumpModeSpansJob"/> still to run waits.</summary>
    internal static readonly TimeSpan CutShortRecheck = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan OffsetChange = TimeSpan.FromHours(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="PumpModeSpanRefold.MaxConcurrency"/>
    public int MaxConcurrency => PumpModeSpanRefold.MaxConcurrency;

    public string ConcurrencyGroup => PumpModeSpanRefold.ConcurrencyGroup;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var statuses = run.Services.GetRequiredService<IDeviceStatusService>();
        if (run.Cursor is { Page: { } startMinute } cursor)
        {
            if (cursor.Id is not { } after)
            {
                return await PumpModeSpanRefold.RunAsync(
                    run, startMinute, cursor.At, PumpFoldSpans.SuspensionsAndLoopModes, moveEndsWithStarts: true,
                    inputsPerRun, logger, ct);
            }

            var (last, written) = await statuses.CorrectCareLinkClocksAsync(after, clocksPerRun, ct);
            logger.LogInformation(
                "Corrected {Count} CareLink pump clock(s) for tenant {TenantId}", written, run.Tenant!.TenantId);
            return JobOutcome.Resume(new JobCursor(Id: last, Page: startMinute), run.StartedAt);
        }

        if (await statuses.FindFirstMisdatedCareLinkClockAsync(ct) is not { } misdated)
            return JobOutcome.Done;
        var (first, offset) = misdated;

        if (await run.Services.GetRequiredService<IJobLedger>()
                .IsPendingAsync(RefoldCutShortPumpModeSpansJob.JobName, run.Tenant!.TenantId, ct))
        {
            logger.LogWarning(
                "CareLink pump clocks for tenant {TenantId} wait for {Job} to finish; checking again in {Recheck}",
                run.Tenant.TenantId, RefoldCutShortPumpModeSpansJob.JobName, CutShortRecheck);
            return JobOutcome.Resume(null, run.StartedAt + CutShortRecheck);
        }

        var earliest = first + (offset < TimeSpan.Zero ? offset : TimeSpan.Zero) - OffsetChange;
        var start = await PumpModeSpanRefold.WindowStartAsync(
            run.Services.GetRequiredService<IStateSpanRepository>(), statuses, earliest, PumpFoldSpans.SuspensionsAndLoopModes, ct);
        return JobOutcome.Resume(new JobCursor(Id: Guid.Empty, Page: PumpModeSpanRefold.WholeMinutes(start)), run.StartedAt);
    }
}
