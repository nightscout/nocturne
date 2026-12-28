using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// Sends the documents of a <see cref="WriteOrigin.Live"/> write to their legacy storage collection, as
/// the NS v3 socket names them: creates, then updates, then deletes. It covers the collections whose
/// write is published as the legacy document itself: food and settings, which have no V4 record, and
/// profiles and device statuses, which are written as several V4 records and announced whole.
/// </summary>
/// <remarks>
/// A change that deletes more than <see cref="AuditedBulkDeleteExtensions.BroadcastMaterializationCap"/>
/// documents is sent as one <see cref="StorageBulkDeleteEvent"/> rather than one event per document.
/// A profile is announced without the phone remote commands go to, since one group holds every reader: the app
/// that sends commands reads it over HTTP.
/// </remarks>
/// <param name="broadcast">The sends.</param>
/// <param name="served">None in tests of one write.</param>
internal sealed class LegacyStorageRecordChangeSubscriber(
    ISignalRBroadcastService broadcast, ServedDocuments? served = null) : IRecordChangeSubscriber
{
    internal static readonly IReadOnlyDictionary<Type, string> Collections = new Dictionary<Type, string>
    {
        [typeof(Food)] = RealtimeCategories.Food,
        [typeof(Settings)] = RealtimeCategories.Settings,
        [typeof(Profile)] = RealtimeCategories.Profiles,
        [typeof(DeviceStatus)] = RealtimeCategories.DeviceStatus,
    };

    public RecordChangeStage Stage => RecordChangeStage.Announce;

    public async Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            if (change.Origin != WriteOrigin.Live || !Collections.TryGetValue(change.RecordType, out var collection))
                continue;

            if (served is null || !change.HasRecords || !ServedDocuments.Corrects(change.RecordType))
            {
                await SendAsync();
                continue;
            }

            await served.AnnounceAsync(
                change.RecordType,
                change.Created.Concat(change.Updated),
                change.Deleted.Select(document => (Id: ServedDocuments.IdOf(document), Document: document))
                    .Where(deleted => deleted.Id is not null)
                    .Select(deleted => (deleted.Id!, (object?)deleted.Document)),
                SendAsync,
                new DocumentSends(CreateAsync, UpdateAsync, DeleteAsync));

            async Task SendAsync()
            {
                foreach (var document in change.Created)
                    await CreateAsync(document);

                foreach (var document in change.Updated)
                    await UpdateAsync(document);

                if (change.Deleted.Count > AuditedBulkDeleteExtensions.BroadcastMaterializationCap)
                {
                    await broadcast.BroadcastStorageDeleteAsync(
                        collection, new StorageBulkDeleteEvent(collection, change.Deleted.Count));
                    return;
                }

                foreach (var document in change.Deleted)
                    await DeleteAsync((document as IProcessableDocument)?.Id, document);
            }

            Task CreateAsync(object document) =>
                broadcast.BroadcastStorageCreateAsync(collection, new StorageDocumentEvent(collection, Announced(document)));

            Task UpdateAsync(object document) =>
                broadcast.BroadcastStorageUpdateAsync(collection, new StorageDocumentEvent(collection, Announced(document)));

            Task DeleteAsync(string? id, object? document) =>
                broadcast.BroadcastStorageDeleteAsync(collection, new StorageDeleteEvent(collection, id, document is null ? null : Announced(document)));
        }
    }

    private static object Announced(object document) =>
        document is Profile profile ? profile.WithoutPushTarget() : document;
}
