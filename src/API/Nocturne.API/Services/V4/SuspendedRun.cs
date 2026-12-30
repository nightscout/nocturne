using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The stored pump snapshots in a row that say suspended, none more than <see cref="PumpSuspensionFold.Expiry"/> after the
/// one before it: what one suspension is made of when they all arrive in order.
/// </summary>
/// <param name="Since">When the first of them was sent.</param>
/// <param name="Last">When the last of them was sent.</param>
/// <param name="Ids">All of them, by date.</param>
internal readonly record struct SuspendedRun(DateTime Since, DateTime Last, IReadOnlyList<Guid> Ids)
{
    public Guid LastId => Ids[^1];

    /// <summary>The first stored snapshot after the run that says delivering, of one that <see cref="AroundAsync"/> read.</summary>
    public PumpSnapshot? Delivering { get; init; }

    /// <summary>When the run up to the snapshot sent at <paramref name="last"/> began.</summary>
    public static async Task<DateTime> SinceAsync(
        IPumpSnapshotRepository snapshots, DateTime last, DateTime? storedBy, CancellationToken ct) =>
        (await ReadAsync(snapshots, last, last, storedBy, ct))?.Since ?? last;

    /// <summary>The run that holds the snapshot sent at <paramref name="at"/>, through the next one that says delivering.</summary>
    public static async Task<SuspendedRun?> AroundAsync(
        IPumpSnapshotRepository snapshots, DateTime at, DateTime? storedBy, CancellationToken ct)
    {
        var next = await snapshots.GetFirstDeliveringAfterAsync([at], [], storedBy, ct);
        return await ReadAsync(snapshots, at, next.Count > 0 ? next[0].Timestamp : DateTime.MaxValue, storedBy, ct) is { } run
            ? run with { Delivering = next.FirstOrDefault() }
            : null;
    }

    private static async Task<SuspendedRun?> ReadAsync(
        IPumpSnapshotRepository snapshots, DateTime at, DateTime through, DateTime? storedBy, CancellationToken ct)
    {
        SuspendedRun? run = null;
        var ids = new List<Guid>();
        foreach (var (sent, id) in (await snapshots.GetSuspendedRunAsync(through, storedBy, ct)).OrderBy(p => p.At))
        {
            if (run is { } held && sent - held.Last <= PumpSuspensionFold.Expiry)
                run = held with { Last = sent };
            else if (sent > at)
                break;
            else
                (run, ids) = (new(sent, sent, []), []);
            ids.Add(id);
        }

        return run is { } read ? read with { Ids = ids } : null;
    }
}
