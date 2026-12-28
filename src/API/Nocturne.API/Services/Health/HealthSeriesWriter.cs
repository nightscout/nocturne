using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Health;

/// <summary>
/// The writes of a health series: each goes to <see cref="IHealthSeriesRepository{T}"/> and, once
/// committed, is broadcast as a storage event on <paramref name="collection"/>, except a create with
/// <see cref="WriteOrigin.Backfill"/>.
/// </summary>
/// <typeparam name="T">The domain record type.</typeparam>
internal sealed class HealthSeriesWriter<T>(
    IHealthSeriesRepository<T> repository,
    IDocumentProcessingService documentProcessingService,
    ISignalRBroadcastService signalRBroadcastService,
    string collection,
    IUpstreamDeletion<Activity>? upstreamDeletion = null,
    ServedDocuments? served = null)
    where T : class, IProcessableDocument
{
    public async Task<IEnumerable<T>> CreateAsync(IEnumerable<T> records, WriteOrigin origin, CancellationToken ct)
    {
        var processed = documentProcessingService.ProcessDocuments(records.ToList()).ToList();
        var result = (await repository.UpsertAsync(processed, ct)).ToList();

        if (origin == WriteOrigin.Live)
            await AnnounceAsync(result, [], () => BroadcastCreatedAsync(result));

        return result;
    }

    public async Task<T?> UpdateAsync(string id, T record, CancellationToken ct)
    {
        var result = await repository.UpdateAsync(id, record, ct);
        if (result is null)
            return null;

        await AnnounceAsync([result], [], () => BroadcastUpdatedAsync(result, id));
        return result;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct)
    {
        return await upstreamDeletion.AroundAsync(id, DeleteAndAnnounceAsync, deleted => deleted, ct);

        async Task<bool> DeleteAndAnnounceAsync()
        {
            // The id may be another one of the record than the one clients hold it by.
            var servedId = (await repository.GetByIdAsync(id, ct))?.Id ?? id;
            if (!await repository.DeleteAsync(id, ct))
                return false;

            await AnnounceAsync([], [(servedId, null)], () => BroadcastDeletedAsync(servedId));
            return true;
        }
    }

    private Task AnnounceAsync(IReadOnlyList<T> written, IReadOnlyList<(string Id, object? Record)> deleted, Func<Task> send) =>
        served is null
            ? send()
            : served.AnnounceAsync(
                typeof(T),
                written,
                deleted,
                send,
                new DocumentSends(
                    record => BroadcastCreatedAsync([(T)record]),
                    record => BroadcastUpdatedAsync((T)record, ((T)record).Id!),
                    (id, _) => BroadcastDeletedAsync(id)));

    private Task BroadcastCreatedAsync(IReadOnlyList<T> records) =>
        signalRBroadcastService.BroadcastStorageCreateAsync(collection, new { collection, data = records, count = records.Count });

    private Task BroadcastUpdatedAsync(T record, string id) =>
        signalRBroadcastService.BroadcastStorageUpdateAsync(collection, new { collection, data = record, id });

    private Task BroadcastDeletedAsync(string id) =>
        signalRBroadcastService.BroadcastStorageDeleteAsync(collection, new StorageDeleteEvent(collection, id));
}
