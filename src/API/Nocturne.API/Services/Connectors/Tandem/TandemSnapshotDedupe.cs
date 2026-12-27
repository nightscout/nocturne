using System.Text.Json;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Connectors.Tandem;

/// <summary>Stored snapshots at one time whose values differ, so none of them is a copy of another.</summary>
/// <param name="Timestamp">The time they are stored at.</param>
/// <param name="Rows">How many there are.</param>
/// <param name="Values">How many different sets of values they hold.</param>
internal sealed record TandemSnapshotTime(DateTime Timestamp, int Rows, int Values);

/// <summary>What <see cref="TandemSnapshotDedupe.RunAsync"/> found, and what an apply deleted.</summary>
/// <param name="Applied">Whether it deleted.</param>
/// <param name="Stopped">Whether the apply stopped before its last delete.</param>
/// <param name="Read">The Tandem pump snapshots read.</param>
/// <param name="Keyed">Those with a legacy id.</param>
/// <param name="Statuses">The statuses they hold: each time and set of values once.</param>
/// <param name="KeptKeyed">Statuses kept as their row with a legacy id.</param>
/// <param name="KeptEarliest">Statuses with no row with a legacy id, kept as their earliest stored row.</param>
/// <param name="CopiesOfKeyed">Rows without a legacy id that copy a status with a row that has one.</param>
/// <param name="CopiesOfEarliest">Rows without a legacy id that copy an earlier stored row of their status.</param>
/// <param name="Differing">The times holding snapshots whose values differ.</param>
/// <param name="Deleted">The copies an apply deleted.</param>
internal sealed record TandemSnapshotDedupeReport(
    bool Applied,
    bool Stopped,
    int Read,
    int Keyed,
    int Statuses,
    int KeptKeyed,
    int KeptEarliest,
    int CopiesOfKeyed,
    int CopiesOfEarliest,
    IReadOnlyList<TandemSnapshotTime> Differing,
    int Deleted)
{
    public int Copies => CopiesOfKeyed + CopiesOfEarliest;
}

/// <summary>
/// Deletes the copies of a tenant's Tandem pump snapshots: a sync that stored the daily status without an
/// id stored one row of it per run. A status is a time and the values stored at it; its rows are kept as
/// the one with a legacy id, else the earliest stored, and every other row of it without a legacy id is a
/// copy. Rows at one time whose values differ are different statuses, and none is deleted for another.
/// A copy is deleted as its stored device status is, with the rest of that status and announced as a
/// delete, system-attributed. It reads and writes stored rows only; a second run deletes nothing.
/// </summary>
/// <remarks>Runs in a <see cref="Nocturne.Infrastructure.Data.Services.TenantJobScope"/> of the tenant.</remarks>
internal sealed class TandemSnapshotDedupe(IPumpSnapshotRepository pumpSnapshots, IDeviceStatusService deviceStatuses)
{
    private const int Page = 1000;

    /// <summary>
    /// The columns that are not a status's values: the row's own ids, the status write that stored it
    /// (one correlation id per run), and when it was stored.
    /// </summary>
    private static readonly string[] NotValues =
    [
        nameof(PumpSnapshot.Id), nameof(PumpSnapshot.LegacyId), nameof(PumpSnapshot.SyncIdentifier),
        nameof(PumpSnapshot.CorrelationId), nameof(PumpSnapshot.CreatedAt), nameof(PumpSnapshot.ModifiedAt),
    ];

    /// <param name="from">The first stored date to read, or null for no lower bound.</param>
    /// <param name="to">The last stored date to read, or null for no upper bound.</param>
    /// <param name="apply">Whether to delete, rather than only report what a delete would remove.</param>
    /// <param name="stop">Once cancelled, an apply deletes nothing more and reports what it deleted.</param>
    /// <param name="ct">The cancellation token.</param>
    public async Task<TandemSnapshotDedupeReport> RunAsync(
        DateOnly? from, DateOnly? to, bool apply, CancellationToken stop, CancellationToken ct)
    {
        var rows = new List<PumpSnapshot>();
        for (var skip = 0; ; skip += Page)
        {
            var page = (await pumpSnapshots.GetAsync(
                from?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                to?.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc),
                null, TandemRedate.Source, Page, skip, false, ct)).ToList();
            rows.AddRange(page);
            if (page.Count < Page)
                break;
        }

        var (report, copies) = Plan(rows);
        if (!apply)
            return report;

        var deleted = 0;
        foreach (var copy in copies)
        {
            if (stop.IsCancellationRequested)
                return report with { Applied = true, Stopped = true, Deleted = deleted };
            if (await deviceStatuses.DeleteDeviceStatusHereAsync(copy.ToString(), ct))
                deleted++;
        }

        return report with { Applied = true, Deleted = deleted };
    }

    /// <summary>The report of a dry run over <paramref name="rows"/>, and the ids of the copies an apply deletes.</summary>
    internal static (TandemSnapshotDedupeReport Report, IReadOnlyList<Guid> Copies) Plan(IReadOnlyCollection<PumpSnapshot> rows)
    {
        var copies = new List<Guid>();
        var differing = new List<TandemSnapshotTime>();
        int statuses = 0, keptKeyed = 0, keptEarliest = 0, copiesOfKeyed = 0, copiesOfEarliest = 0;

        foreach (var time in rows.GroupBy(row => row.Timestamp).OrderBy(group => group.Key))
        {
            var byValues = time.GroupBy(Values).ToList();
            if (byValues.Count > 1)
                differing.Add(new TandemSnapshotTime(time.Key, time.Count(), byValues.Count));

            foreach (var status in byValues)
            {
                statuses++;
                var unkeyed = status.Where(row => row.LegacyId is null)
                    .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToList();
                if (status.Any(row => row.LegacyId is not null))
                {
                    keptKeyed++;
                    copiesOfKeyed += unkeyed.Count;
                    copies.AddRange(unkeyed.Select(row => row.Id));
                }
                else
                {
                    keptEarliest++;
                    copiesOfEarliest += unkeyed.Count - 1;
                    copies.AddRange(unkeyed.Skip(1).Select(row => row.Id));
                }
            }
        }

        return (new TandemSnapshotDedupeReport(
            Applied: false, Stopped: false, rows.Count, rows.Count(row => row.LegacyId is not null), statuses,
            keptKeyed, keptEarliest, copiesOfKeyed, copiesOfEarliest, differing, Deleted: 0), copies);
    }

    private static string Values(PumpSnapshot row)
    {
        var node = JsonSerializer.SerializeToNode(row)!.AsObject();
        foreach (var name in NotValues)
            node.Remove(name);
        return node.ToJsonString();
    }
}
