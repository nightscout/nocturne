using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// Sends the spans of a <see cref="WriteOrigin.Live"/> write through <see cref="StateSpanBroadcast"/>:
/// creates, then updates, then deletes. A client holds what reads show, so a span in
/// <see cref="RecordTypeChange.Hidden"/> goes out as the delete of its id.
/// </summary>
/// <remarks>
/// A span an update moved to another category is published among the deleted in its old category, with
/// the id it keeps. It is sent as deleted only from a broadcast category its new form does not ride.
/// The order of sends is safe on a category move because the two categories are separate groups.
/// </remarks>
/// <param name="broadcast">The sends.</param>
/// <param name="corrections">None in tests of one write.</param>
internal sealed class StateSpanRecordChangeSubscriber(
    ISignalRBroadcastService broadcast, StoredRecordCorrections? corrections = null) : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.Announce;

    public async Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            if (change.Origin != WriteOrigin.Live || !change.HasRecords || change.RecordType != typeof(StateSpan))
                continue;

            if (corrections is null)
            {
                await SendAsync(change);
                continue;
            }

            Guid[] rows =
            [
                .. change.Created.Concat(change.Updated).Concat(change.Deleted).Cast<StateSpan>()
                    .Select(span => span.RecordId).OfType<Guid>()
                    .Union(change.Hidden),
            ];
            await corrections.SendAsync(
                change.RecordType, rows, () => SendAsync(change),
                (record, shown) => CorrectAsync(change, (StateSpan)record, shown));
        }
    }

    /// <summary>
    /// Sends <paramref name="stored"/> as it is now, and its delete to each category <paramref name="change"/> sent it
    /// to and another write moved it out of.
    /// </summary>
    private async Task CorrectAsync(RecordTypeChange change, StateSpan stored, bool shown)
    {
        var category = StateSpanBroadcast.CategoryOf(stored.Category);
        foreach (var left in change.Created.Concat(change.Updated).Cast<StateSpan>()
                     .Where(span => span.RecordId == stored.RecordId && StateSpanBroadcast.CategoryOf(span.Category) != category)
                     .DistinctBy(span => StateSpanBroadcast.CategoryOf(span.Category)))
            await broadcast.StateSpanDeletedAsync(left);

        await (shown ? broadcast.StateSpanUpdatedAsync(stored) : broadcast.StateSpanDeletedAsync(stored));
    }

    private async Task SendAsync(RecordTypeChange change)
    {
        bool IsHidden(StateSpan span) => span.RecordId is { } id && change.Hidden.Contains(id);
        var created = change.Created.Cast<StateSpan>().Where(span => !IsHidden(span)).ToList();
        var updated = change.Updated.Cast<StateSpan>().Where(span => !IsHidden(span)).ToList();
        var hidden = change.Created.Concat(change.Updated).Cast<StateSpan>().Where(IsHidden)
            .Concat(change.Replaced.Cast<StateSpan>());
        var kept = created.Concat(updated)
            .Select(span => (span.Id, Category: StateSpanBroadcast.CategoryOf(span.Category)))
            .ToHashSet();

        foreach (var span in created)
            await broadcast.StateSpanCreatedAsync(span);

        foreach (var span in updated)
            await broadcast.StateSpanUpdatedAsync(span);

        foreach (var span in change.Deleted.Cast<StateSpan>().Concat(hidden)
                     .DistinctBy(span => (span.Id, StateSpanBroadcast.CategoryOf(span.Category)))
                     .Where(span => !kept.Contains((span.Id, StateSpanBroadcast.CategoryOf(span.Category)))))
            await broadcast.StateSpanDeletedAsync(span);
    }
}
