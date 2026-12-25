using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// Sends the records of a <see cref="WriteOrigin.Live"/> write to their V4 category group with a
/// <c>recordType</c> discriminator: creates, then updates, then deleted ids. A client holds what reads show,
/// so a record in <see cref="RecordTypeChange.Hidden"/> goes out as the delete of its id. A type absent from
/// <see cref="V4BroadcastMap"/> (the dormant <c>therapy</c> family) sends nothing.
/// </summary>
/// <remarks>
/// <c>doc</c> is typed <see cref="object"/> so the hub serialises the record by its runtime type: a
/// property typed <see cref="Nocturne.Core.Models.V4.IV4Record"/> would serialise only the interface's
/// members.
/// </remarks>
/// <param name="broadcast">The sends.</param>
/// <param name="corrections">None in tests of one write.</param>
internal sealed class SignalRRecordChangeSubscriber(
    ISignalRBroadcastService broadcast, StoredRecordCorrections? corrections = null) : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.Announce;

    public async Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            if (change.Origin != WriteOrigin.Live
                || !V4BroadcastMap.TryGet(change.RecordType, out var category, out var recordType))
                continue;

            if (corrections is null)
            {
                await SendAsync();
                continue;
            }

            Guid[] rows =
            [
                .. change.Created.Concat(change.Updated).Concat(change.Deleted).Cast<IV4Record>().Select(record => record.Id)
                    .Union(change.Hidden),
            ];
            await corrections.SendAsync(
                change.RecordType, rows, SendAsync,
                (record, shown) => shown ? UpdateAsync(record) : DeleteAsync(((IV4Record)record).Id));

            async Task SendAsync()
            {
                var hidden = change.Hidden.ToHashSet();
                foreach (var record in Shown(change.Created, hidden))
                    await broadcast.BroadcastStorageCreateAsync(category, new { colName = category, recordType, doc = (object)record });

                foreach (var record in Shown(change.Updated, hidden))
                    await UpdateAsync(record);

                foreach (var id in change.Deleted.Cast<IV4Record>().Select(record => record.Id).Union(hidden))
                    await DeleteAsync(id);
            }

            Task UpdateAsync(object record) =>
                broadcast.BroadcastStorageUpdateAsync(category, new { colName = category, recordType, doc = record });

            Task DeleteAsync(Guid id) =>
                broadcast.BroadcastStorageDeleteAsync(category, new { colName = category, recordType, id });
        }
    }

    private static IEnumerable<object> Shown(IReadOnlyList<object> records, HashSet<Guid> hidden) =>
        records.Where(record => record is not IV4Record { Id: var id } || !hidden.Contains(id));
}
