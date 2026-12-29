using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// A run of suspended statuses (<see cref="SuspendedRun"/>) that a resume event is dated inside. The suspension the run
/// reports ended at <see cref="Resume"/>, and the statuses after it repeat that suspension: they open none, whichever
/// record arrived first. The next suspension of the statuses starts with the next run, so a new one that the pump reports
/// before any status says that it delivers is not seen, unless a suspend event reports it.
/// </summary>
/// <param name="Resume">The first resume event after the run began.</param>
/// <param name="First">The key of the span the first status of the run opens (<see cref="PumpSuspensionSpanKeys"/>).</param>
/// <param name="Later">The keys of those the others open.</param>
/// <param name="Delivering">The status that says the pump delivers after the run, when one is stored.</param>
/// <param name="End">
/// What <paramref name="Delivering"/> ends as a resume (<see cref="PumpModeFolder.ResumeOf"/>): long after the last status of
/// the run it does not say when the pump resumed.
/// </param>
internal sealed record ResumedRun(
    PumpModeSpanClock.Transition Resume, string First, IReadOnlySet<string> Later, PumpModeSpanClock.Transition? Delivering,
    PumpModeSpanClock.Transition? End)
{
    /// <summary>The spans of the run whose end a person set.</summary>
    private IReadOnlySet<StateSpan> EndedByAPerson { get; init; } = new HashSet<StateSpan>();

    /// <summary>
    /// The runs that hold the suspended statuses sent at <paramref name="sent"/> and that one of the resume events
    /// <paramref name="resumesBetween"/> reads is dated inside. Reads into <paramref name="spans"/> the suspensions their
    /// statuses opened.
    /// </summary>
    /// <remarks>
    /// A resume that arrived before the first status of a run was sent ended an earlier suspension, although a pump clock
    /// that is behind can date that status before it.
    /// </remarks>
    /// <param name="snapshots">Reads the statuses.</param>
    /// <param name="stateSpans">Reads the suspensions.</param>
    /// <param name="sent">When the statuses were sent.</param>
    /// <param name="resumesBetween">The stored resume events from a time through another, among any others.</param>
    /// <param name="spans">The spans the fold holds.</param>
    /// <param name="storedBy">Given, only the snapshots stored by then are read.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<IReadOnlyList<ResumedRun>> ReadAsync(
        IPumpSnapshotRepository snapshots, IStateSpanService stateSpans, IEnumerable<DateTime> sent,
        Func<DateTime, DateTime, Task<IReadOnlyList<DeviceEvent>>> resumesBetween, SpanState spans, DateTime? storedBy, CancellationToken ct)
    {
        var read = new List<SuspendedRun>();
        var resumed = new List<ResumedRun>();
        foreach (var at in sent.Distinct().Order())
        {
            if (read.Any(r => r.Since <= at && at <= r.Last)
                || await SuspendedRun.AroundAsync(snapshots, at, storedBy, ct) is not { } run)
                continue;
            read.Add(run);
            var ends = await snapshots.GetByIdsPastClampAsync([.. new[] { run.Ids[0], run.LastId }.Distinct()], ct);
            if (ends.FirstOrDefault(p => p.Id == run.Ids[0]) is not { } first || ends.FirstOrDefault(p => p.Id == run.LastId) is not { } last)
                continue;

            var from = PumpModeFolder.TransitionOf(first).At;
            PumpModeSpanClock.Transition? delivering = run.Delivering is { } next ? PumpModeFolder.TransitionOf(next) : null;
            var through = TimeBounds.Earlier(run.Last + PumpSuspensionFold.Expiry, delivering?.At);
            var resume = (await resumesBetween(from, TimeBounds.Later(from, through)))
                .Where(e => e.Timestamp > from && e.Timestamp <= through && e.CreatedAt > first.Timestamp).MinBy(e => e.Timestamp);
            if (resume is null || resume.Timestamp == delivering?.At)
                continue;
            resumed.Add(new(
                new(resume.Timestamp, resume.CreatedAt), PumpSuspensionSpanKeys.OfStatus(first.Id),
                run.Ids.Skip(1).Select(PumpSuspensionSpanKeys.OfStatus).ToHashSet(StringComparer.Ordinal), delivering,
                run.Delivering is null ? null : PumpModeFolder.ResumeOf(run.Delivering, last) with { SuspendedSince = run.Since }));
        }

        if (resumed.Count == 0)
            return [];
        await PumpSuspensionFold.ReadSpansAsync(stateSpans, spans, [.. resumed.SelectMany(r => r.Later.Append(r.First))], [], [], ct);
        var repeated = spans[StateSpanCategory.PumpMode].Where(s => s.EndTimestamp is not null && resumed.Any(r => r.Repeats(s))).ToList();
        if (repeated.Count == 0)
            return resumed;
        var ids = await stateSpans.GetEndedByAPersonAsync([.. repeated.Select(s => s.RecordId).OfType<Guid>()], ct);
        var kept = repeated.Where(s => s.RecordId is { } id && ids.Contains(id)).ToHashSet<StateSpan>(ReferenceEqualityComparer.Instance);
        return kept.Count == 0 ? resumed : [.. resumed.Select(r => r with { EndedByAPerson = kept })];
    }

    /// <summary>Whether the suspend under <paramref name="key"/> is of the run.</summary>
    public bool Holds(string key) => key == First || Later.Contains(key);

    /// <summary>Whether <paramref name="suspend"/> repeats, after the resume, the suspension that it ended.</summary>
    public bool Repeats(PumpTransition.Suspend suspend) => Later.Contains(suspend.Key) && suspend.At >= Resume.At;

    /// <summary>
    /// Whether <paramref name="span"/> suspends time after the resume that only the statuses of the run report, and no
    /// person set its end.
    /// </summary>
    public bool Repeats(StateSpan span) =>
        span.OriginalId is { } key && Later.Contains(key) && span.StartTimestamp >= Resume.At && span.EndTimestamp != span.StartTimestamp
        && !EndedByAPerson.Contains(span);
}
