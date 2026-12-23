using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The stored pump snapshots around a batch that say whether the pump is suspended, and which of those that say so
/// expired: no later one said so for <see cref="PumpSuspensionFold.Expiry"/>, as <see cref="PumpSuspensionFold"/>
/// describes. Of those dated alike, the one with the lowest id stands for all.
/// </summary>
internal sealed class ReportedSuspensions
{
    /// <summary>
    /// A suspension <see cref="Status"/> reported that no later snapshot confirmed or ended in time, and
    /// <see cref="First"/>, the first snapshot after it, whatever it says, which gives its end
    /// (<see cref="PumpModeSpanClock"/>).
    /// </summary>
    public sealed record Expiry(PumpSnapshot Status, PumpSnapshot First)
    {
        /// <summary>The snapshot that ended the silence, when it says the pump delivers.</summary>
        public PumpSnapshot? Delivering { get; init; }
    }

    /// <summary>
    /// A stored snapshot that said suspended, <see cref="Status"/>, and the first after it that says,
    /// <see cref="Next"/>, when that one came in time and the first may have expired without it: it is of the batch and
    /// another snapshot after the first was already stored, or it says the pump delivers and was stored before the first.
    /// </summary>
    public sealed record LateReport(PumpSnapshot Status, PumpSnapshot Next);

    private readonly List<PumpSnapshot> _dated;
    private readonly HashSet<Guid> _batch;
    private readonly HashSet<Guid> _expired;

    private ReportedSuspensions(
        List<PumpSnapshot> snapshots, List<PumpSnapshot> dated, HashSet<Guid> batch, List<Expiry> expiries,
        List<LateReport> late)
    {
        Snapshots = snapshots;
        _dated = dated;
        _batch = batch;
        Expiries = expiries;
        Late = late;
        _expired = [.. expiries.Select(e => e.Status.Id)];
    }

    /// <summary>The snapshots that say whether the pump is suspended, in date order, then id order.</summary>
    public List<PumpSnapshot> Snapshots { get; }

    public IReadOnlyList<Expiry> Expiries { get; }

    /// <summary>The snapshots that may have expired before the batch arrived, and no longer do.</summary>
    public IReadOnlyList<LateReport> Late { get; }

    /// <summary>
    /// The snapshots around <paramref name="batch"/>. It reads past <paramref name="timeline"/> only when the snapshots
    /// next to the batch do not say, and nothing for a batch that says nothing while the pump is not suspended: an app
    /// that never says would have every upload read back to the start of its history.
    /// </summary>
    /// <param name="repository">Reads the snapshots.</param>
    /// <param name="batch">The snapshots folded.</param>
    /// <param name="timeline">The snapshots around them (<see cref="IPumpSnapshotRepository.GetTimelineAsync"/>).</param>
    /// <param name="holdsASuspension">Whether a snapshot's suspension is open or overlaps the batch.</param>
    /// <param name="storedBy">Given, only the snapshots stored by then are read.</param>
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<ReportedSuspensions> ReadAsync(
        IPumpSnapshotRepository repository, IReadOnlyList<PumpSnapshot> batch, IReadOnlyList<PumpSnapshot> timeline,
        bool holdsASuspension, DateTime? storedBy, CancellationToken ct)
    {
        if (!holdsASuspension && batch.All(p => p.Suspended is null))
            return new([], [], [], [], []);

        var from = batch.Min(p => p.Timestamp);
        var through = batch.Max(p => p.Timestamp);
        DateTime? before = SaysNothing(timeline.Where(p => p.Timestamp < from)) ? from : null;
        DateTime? after = SaysNothing(timeline.Where(p => p.Timestamp > through)) ? through : null;
        IReadOnlyList<PumpSnapshot> further = before is null && after is null
            ? []
            : await repository.GetNearestReportingAsync(before, after, storedBy, ct);
        var snapshots = timeline.Concat(further).Where(p => p.Suspended is not null).DistinctBy(p => p.Id)
            .OrderBy(p => p.Timestamp).ThenBy(p => p.Id).ToList();
        var dated = snapshots.DistinctBy(p => p.Timestamp).ToList();

        var batched = batch.Select(p => p.Id).ToHashSet();
        var newest = timeline.Select(p => p.Timestamp).Append(through).Max();
        var expiries = new List<Expiry>();
        var late = new List<LateReport>();
        for (var i = 0; i < dated.Count; i++)
        {
            var status = dated[i];
            if (status.Suspended != true)
                continue;

            var expiresAt = status.Timestamp + PumpSuspensionFold.Expiry;
            var next = i + 1 < dated.Count ? dated[i + 1] : null;
            // The timeline holds nothing after the batch only when nothing is stored there.
            var first = next?.Timestamp <= expiresAt || (next is null && newest <= through && newest <= expiresAt)
                ? null
                : await repository.GetFirstOfSilenceAsync(status.Timestamp, expiresAt, storedBy, ct);
            if (first is not null)
            {
                var endsTheSilence = next?.Suspended == false
                    && !timeline.Any(p => p.Timestamp > expiresAt && p.Timestamp < next.Timestamp);
                expiries.Add(new(status, first) { Delivering = endsTheSilence ? next : null });
            }
            else if (next is not null && !batched.Contains(status.Id)
                && ((batched.Contains(next.Id) && timeline.Any(p => p.Timestamp > status.Timestamp && !batched.Contains(p.Id)))
                    || (next.Suspended == false && status.CreatedAt > next.CreatedAt)))
            {
                late.Add(new(status, next));
            }
        }

        return new(snapshots, dated, batched, expiries, late);
    }

    private static bool SaysNothing(IEnumerable<PumpSnapshot> beside)
    {
        var snapshots = beside.ToList();
        return snapshots.Count > 0 && snapshots.All(p => p.Suspended is null);
    }

    /// <summary>
    /// The snapshot that says the pump is still suspended at <paramref name="at"/>: the newest before it that says
    /// whether it is, when that one says suspended and has not expired.
    /// </summary>
    public PumpSnapshot? SuspendedBefore(DateTime at) =>
        NewestBefore(_dated, at) is { Suspended: true } status && !_expired.Contains(status.Id) ? status : null;

    /// <summary>
    /// Whether the newest snapshot before <paramref name="at"/> that says is one of the batch and says suspended, so an
    /// end that an expiry gave there before the batch arrived no longer holds.
    /// </summary>
    public bool BatchSuspendsAt(DateTime at) =>
        NewestBefore(_dated, at) is { Suspended: true } status && _batch.Contains(status.Id);

    /// <summary>
    /// The snapshots of the batch, from <see cref="LateReport.Next"/> of <paramref name="late"/> on, that say suspended
    /// with none between that says something else, was stored before, or expired.
    /// </summary>
    public IEnumerable<PumpSnapshot> RunOf(LateReport late)
    {
        foreach (var snapshot in _dated.SkipWhile(p => p.Timestamp < late.Next.Timestamp))
        {
            if (snapshot.Suspended != true || !_batch.Contains(snapshot.Id))
                yield break;
            yield return snapshot;
            if (_expired.Contains(snapshot.Id))
                yield break;
        }
    }

    /// <summary>
    /// Whether <paramref name="snapshot"/> expired by one stored no sooner than it, so the end that expiry gave counts
    /// what it says already.
    /// </summary>
    public bool ExpiredSinceItArrived(PumpSnapshot snapshot) =>
        Expiries.Any(e => e.Status.Id == snapshot.Id && e.First.CreatedAt >= snapshot.CreatedAt);

    /// <summary>Whether <paramref name="snapshot"/> says that the pump delivers and ended a silence that expired a suspension.</summary>
    public bool EndsASilence(PumpSnapshot snapshot) => Expiries.Any(e => e.Delivering?.Id == snapshot.Id);

    /// <summary>The snapshots that say suspended where the one before them does not, or expired.</summary>
    public IEnumerable<PumpSnapshot> Suspends() =>
        Snapshots.Where((p, i) => p.Suspended == true && i > 0
            && (Snapshots[i - 1].Suspended != true || _expired.Contains(Snapshots[i - 1].Id)));

    /// <summary>The last of <paramref name="dated"/>, one snapshot a date in date order, dated before <paramref name="at"/>.</summary>
    public static PumpSnapshot? NewestBefore(List<PumpSnapshot> dated, DateTime at)
    {
        var (low, high) = (0, dated.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (dated[middle].Timestamp < at)
                low = middle + 1;
            else
                high = middle;
        }

        return low == 0 ? null : dated[low - 1];
    }
}
