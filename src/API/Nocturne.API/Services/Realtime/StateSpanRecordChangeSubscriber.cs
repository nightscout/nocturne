using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// Sends the spans of a <see cref="WriteOrigin.Live"/> write through <see cref="StateSpanBroadcast"/>:
/// creates, then updates, then deletes.
/// </summary>
/// <remarks>
/// A span an update moved to another category is published among the deleted in its old category, with
/// the id it keeps. It is sent as deleted only from a broadcast category its new form does not ride.
/// The order of sends is safe on a category move because the two categories are separate groups.
/// </remarks>
internal sealed class StateSpanRecordChangeSubscriber(ISignalRBroadcastService broadcast) : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.Announce;

    public async Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            if (change.Origin != WriteOrigin.Live || !change.HasRecords || change.RecordType != typeof(StateSpan))
                continue;

            var created = change.Created.Cast<StateSpan>().ToList();
            var updated = change.Updated.Cast<StateSpan>().ToList();
            var kept = created.Concat(updated)
                .Select(span => (span.Id, Category: StateSpanBroadcast.CategoryOf(span.Category)))
                .ToHashSet();

            foreach (var span in created)
                await broadcast.StateSpanCreatedAsync(span);

            foreach (var span in updated)
                await broadcast.StateSpanUpdatedAsync(span);

            foreach (var span in change.Deleted.Cast<StateSpan>()
                         .Where(span => !kept.Contains((span.Id, StateSpanBroadcast.CategoryOf(span.Category)))))
                await broadcast.StateSpanDeletedAsync(span);
        }
    }
}
