using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The stored records a pump-mode fold folds again after a batch: for each record of the batch, every stored
/// record at the first date after it that is not in the batch, with the record of the batch it follows. That one
/// is its prior now, and its transition was judged against the one before. They are in date order, then id order.
/// </summary>
/// <remarks>
/// Every record at that date, not one: records stored together share a date and may differ in state, and their
/// ids give no order in time between them. The id order only makes every fold take them in one order.
/// </remarks>
internal static class PumpFoldSuccessors
{
    public static Dictionary<Guid, (T Successor, T Follows)> Of<T>(IEnumerable<T> batch, IEnumerable<T> stored)
        where T : IV4Record
    {
        var batched = batch.ToList();
        var ids = batched.Select(r => r.Id).ToHashSet();
        var timeline = stored.OrderBy(r => r.Timestamp).ThenBy(r => r.Id).ToList();
        var successors = new Dictionary<Guid, (T Successor, T Follows)>();
        var next = 0;
        foreach (var record in batched.OrderBy(r => r.Timestamp))
        {
            while (next < timeline.Count && timeline[next].Timestamp <= record.Timestamp)
                next++;
            for (var at = next; at < timeline.Count && timeline[at].Timestamp == timeline[next].Timestamp; at++)
            {
                if (!ids.Contains(timeline[at].Id))
                    successors[timeline[at].Id] = (timeline[at], record);
            }
        }

        return successors;
    }
}
