using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Services.V4;

/// <summary>
/// A job that rebuilds a tenant's suspensions (<see cref="PumpModeSpanRefold"/>) from the start of the span
/// <see cref="FirstAsync"/> finds. The first run finds the window (<see cref="PumpModeSpanRefold.WindowStartAsync"/>)
/// once none of <see cref="WaitsFor"/> is still to run (<see cref="PumpModeSpanRefold.WaitForAsync"/>), or is done
/// when it finds no span; the runs after it are <see cref="PumpModeSpanRefold.RunAsync"/>.
/// </summary>
internal abstract class PumpSuspensionRefoldJob(ILogger logger, int inputsPerRun) : PumpModeSpanRefoldJob
{
    /// <summary>The row id and start of the first span the rebuild starts from, or null when there is none.</summary>
    protected abstract Task<(Guid Id, DateTime Start)?> FirstAsync(IStateSpanRepository store, CancellationToken ct);

    /// <summary>The rebuilds this one waits for.</summary>
    protected virtual IReadOnlyList<string> WaitsFor => [];

    public sealed override async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        if (run.Cursor is { Page: { } startMinute } cursor)
            return await PumpModeSpanRefold.RunAsync(
                run, startMinute, cursor.At, PumpFoldSpans.Suspensions, moveEndsWithStarts: false, inputsPerRun, logger, ct);

        var store = run.Services.GetRequiredService<IStateSpanRepository>();
        if (await FirstAsync(store, ct) is not { } first)
            return JobOutcome.Done;
        if (await PumpModeSpanRefold.WaitForAsync(run, WaitsFor, logger, ct) is { } wait)
            return wait;

        var start = await PumpModeSpanRefold.WindowStartAsync(
            store, run.Services.GetRequiredService<IDeviceStatusService>(), first.Start, PumpFoldSpans.Suspensions, ct);
        logger.LogInformation(
            "{Job} rebuilds the suspensions of tenant {TenantId} from {From}, for span {SpanId} starting {Start}",
            Name, run.RequiredTenant.TenantId, start, first.Id, first.Start);
        return JobOutcome.Resume(new JobCursor(Page: PumpModeSpanRefold.WholeMinutes(start)), run.StartedAt);
    }
}
