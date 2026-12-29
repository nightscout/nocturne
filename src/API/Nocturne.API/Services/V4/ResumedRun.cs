using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// A run of suspended statuses (<see cref="SuspendedRun"/>) that a resume event is dated inside. The suspension the run
/// reports ended at <see cref="Resume"/>, and the statuses after it repeat that suspension: they open none, whichever
/// record arrived first. The next one starts at a suspended status after a delivering one.
/// </summary>
/// <param name="Resume">The first resume event after the run began.</param>
/// <param name="Keys">The keys of the spans the statuses of the run open (<see cref="PumpSuspensionSpanKeys"/>).</param>
/// <param name="Delivering">The status that says the pump delivers after the run, when one is stored.</param>
internal sealed record ResumedRun(
    PumpModeSpanClock.Transition Resume, IReadOnlySet<string> Keys, PumpModeSpanClock.Transition? Delivering)
{
    /// <summary>The run that holds the suspended status sent at <paramref name="at"/>, when a resume event is dated inside it.</summary>
    /// <param name="snapshots">Reads the statuses.</param>
    /// <param name="at">When the status was sent.</param>
    /// <param name="firstResumeAfter">The first stored resume event after a time.</param>
    /// <param name="storedBy">Given, only the snapshots stored by then are read.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<ResumedRun?> AroundAsync(
        IPumpSnapshotRepository snapshots, DateTime at, Func<DateTime, Task<DeviceEvent?>> firstResumeAfter, DateTime? storedBy,
        CancellationToken ct)
    {
        if (await SuspendedRun.AroundAsync(snapshots, at, storedBy, ct) is not { } run
            || (await snapshots.GetByIdsPastClampAsync([run.Ids[0]], ct)).FirstOrDefault() is not { } first)
            return null;

        var resume = await firstResumeAfter(PumpModeFolder.TransitionOf(first).At);
        PumpModeSpanClock.Transition? delivering = run.Delivering is { } next ? PumpModeFolder.TransitionOf(next) : null;
        return resume is null || resume.Timestamp >= delivering?.At || resume.Timestamp > run.Last + PumpSuspensionFold.Expiry
            ? null
            : new(
                new(resume.Timestamp, resume.CreatedAt),
                run.Ids.Select(PumpSuspensionSpanKeys.OfStatus).ToHashSet(StringComparer.Ordinal), delivering);
    }

    /// <summary>Whether <paramref name="suspend"/> repeats, after the resume, the suspension that it ended.</summary>
    public bool Repeats(PumpTransition.Suspend suspend) => Keys.Contains(suspend.Key) && suspend.At >= Resume.At;

    /// <summary>Whether <paramref name="span"/> suspends time after the resume that only the statuses of the run report.</summary>
    public bool Repeats(StateSpan span) =>
        span.OriginalId is { } key && Keys.Contains(key) && span.StartTimestamp >= Resume.At && span.EndTimestamp != span.StartTimestamp;
}
