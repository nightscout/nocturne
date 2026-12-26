using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data;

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
/// The runs after correct <see cref="ClocksPerRun"/> snapshots each, by date and row id, which the cursor holds
/// (<see cref="JobCursor.Id"/> is <see cref="Guid.Empty"/> before the first). An id with no date is a place in the order
/// of row ids, which an older version walked by, so the walk starts again; the rest is
/// <see cref="PumpModeSpanRefold.RunAsync"/>. A corrected clock names the instant the snapshot is dated,
/// so a run again finds nothing to correct.</para>
/// <para>It does not start while <see cref="RefoldCutShortPumpModeSpansJob"/> has still to run for the tenant
/// (<see cref="PumpModeSpanRefold.WaitForAsync"/>).</para>
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Corrects the clock, a time, of the CareLink pump snapshots, one of which a person may have edited and so sent; no identity changes. The suspension and loop-mode spans it rebuilds as new rows are PumpMode spans, which write-back never sends (RefoldOverlappingPumpSuspensionsJob).")]
internal sealed class RefoldCareLinkPumpClockSpansJob(
    ILogger<RefoldCareLinkPumpClockSpansJob> logger,
    int inputsPerRun = PumpModeSpanRefold.InputsPerRun,
    int clocksPerRun = RefoldCareLinkPumpClockSpansJob.ClocksPerRun)
    : PumpModeSpanRefoldJob
{
    internal const string JobName = "refold-carelink-pump-clock-spans";

    internal const int ClocksPerRun = 2_000;

    private static readonly TimeSpan OffsetChange = TimeSpan.FromHours(1);

    public override string Name => JobName;

    public override async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var statuses = run.Services.GetRequiredService<IDeviceStatusService>();
        if (run.Cursor is { Page: { } startMinute } cursor)
        {
            if (cursor.Id is not { } id)
            {
                return await PumpModeSpanRefold.RunAsync(
                    run, startMinute, cursor.At, PumpFoldSpans.SuspensionsAndLoopModes, moveEndsWithStarts: true,
                    inputsPerRun, logger, ct);
            }

            (DateTime, Guid)? after = cursor.At is { } at ? (at.UtcDateTime, id) : null;
            var (last, written) = await statuses.CorrectCareLinkClocksAsync(after, clocksPerRun, ct);
            logger.LogInformation(
                "Corrected {Count} CareLink pump clock(s) for tenant {TenantId}", written, run.RequiredTenant.TenantId);
            return JobOutcome.Resume(CorrectedTo(last, startMinute), run.StartedAt);
        }

        if (await statuses.FindFirstMisdatedCareLinkClockAsync(ct) is not { } misdated)
            return JobOutcome.Done;
        var (first, offset) = misdated;

        if (await PumpModeSpanRefold.WaitForAsync(run, [RefoldCutShortPumpModeSpansJob.JobName], logger, ct) is { } wait)
            return wait;

        var earliest = first + (offset < TimeSpan.Zero ? offset : TimeSpan.Zero) - OffsetChange;
        var start = await PumpModeSpanRefold.WindowStartAsync(
            run.Services.GetRequiredService<IStateSpanRepository>(), statuses, earliest, PumpFoldSpans.SuspensionsAndLoopModes, ct);
        return JobOutcome.Resume(new JobCursor(Id: Guid.Empty, Page: PumpModeSpanRefold.WholeMinutes(start)), run.StartedAt);
    }

    private static JobCursor CorrectedTo((DateTime At, Guid Id)? last, int startMinute) => last is var (at, id)
        ? new JobCursor(At: new DateTimeOffset(at, TimeSpan.Zero), Id: id, Page: startMinute)
        : new JobCursor(Page: startMinute);
}
