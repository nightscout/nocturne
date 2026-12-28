using Nocturne.API.Services.Realtime;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.WriteBack;

/// <summary>
/// The write-back of one legacy collection, so that upstream ends with what reads serve whatever other write changed a
/// document meanwhile (<see cref="ServedDocuments"/>).
/// </summary>
/// <remarks>
/// The live events of a write go before it and note its documents. A delete notes them here as well, between its
/// commit and the removal upstream: a send that arrives after the removal then finds the note.
/// </remarks>
/// <param name="sends">The sends upstream.</param>
/// <param name="deletion">The removals upstream, by the instance that sends, which knows what upstream accepted from it.</param>
/// <param name="served">What reads serve.</param>
internal sealed class OverlappedWriteBack<T>(IDataEventSink<T> sends, IUpstreamDeletion<T> deletion, ServedDocuments served)
    : IDataEventSink<T>, IUpstreamDeletion<T>
    where T : class
{
    public Task OnCreatedAsync(IReadOnlyList<T> items, CancellationToken ct = default) =>
        SendAsync(items, still => sends.OnCreatedAsync(still, ct), asServed: false);

    public Task OnCreatedAsync(T item, CancellationToken ct = default) => OnCreatedAsync([item], ct);

    public Task OnUpdatedAsync(T item, CancellationToken ct = default) =>
        SendAsync([item], async still =>
        {
            foreach (var current in still)
                await sends.OnUpdatedAsync(current, ct);
        }, asServed: true);

    public Task OnDeletedAsync(T? item, CancellationToken ct = default) => sends.OnDeletedAsync(item, ct);

    public Task OnWrittenAsync(IReadOnlyList<T> items, CancellationToken ct = default) => sends.OnWrittenAsync(items, ct);

    public Task OnBulkDeletedAsync(long deletedCount, CancellationToken ct = default) => sends.OnBulkDeletedAsync(deletedCount, ct);

    public async Task<TResult> DeletingAsync<TResult>(
        IReadOnlyCollection<string> ids, Func<Task<TResult>> delete, Func<TResult, bool> deleted, CancellationToken ct = default,
        Action<IReadOnlyCollection<string>>? committed = null)
    {
        var began = served.Begin();
        IReadOnlyCollection<string> gone = [];
        var result = await deletion.DeletingAsync(ids, delete, deleted, ct, all =>
        {
            gone = all;
            served.NoteUpstreamDelete(all);
            committed?.Invoke(all);
        });

        // The removal may have taken the document of a write that stored a record again meanwhile.
        await CorrectAsync(gone, [], began);
        return result;
    }

    /// <remarks>
    /// The delete was committed before, in another scope perhaps, so a write that stored a record again since may be older
    /// than this one. The deleter notes its records itself, since it alone knows of one whose first send is under way.
    /// </remarks>
    public async Task RemoveAsync(IReadOnlyCollection<string> sentIds, CancellationToken ct = default)
    {
        await deletion.RemoveAsync(sentIds, ct);
        await CorrectAsync(sentIds, [], began: 0);
    }

    public Task RemoveAcceptedAsync(T sent, bool deletedUpstream, CancellationToken ct = default) =>
        deletion.RemoveAcceptedAsync(sent, deletedUpstream, ct);

    /// <summary>
    /// Runs <paramref name="send"/> with those of <paramref name="items"/> that are not deleted yet, then sends what
    /// another write changed again, and removes what one deleted.
    /// </summary>
    /// <param name="items">The documents of the write.</param>
    /// <param name="send">Sends them.</param>
    /// <param name="asServed">
    /// Whether a document another write changed already goes as reads serve it. A create goes as it is first, since it
    /// alone says that the document is new here, which a later delete asks for.
    /// </param>
    private async Task SendAsync(IReadOnlyList<T> items, Func<IReadOnlyList<T>, Task> send, bool asServed)
    {
        var ids = items.Select(ServedDocuments.IdOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var (moved, looked) = await served.ReadMovedAsync(typeof(T), ids);
        List<T> still = [];
        foreach (var item in items)
        {
            if (ServedDocuments.IdOf(item) is not { } id || !moved.TryGetValue(id, out var now))
                still.Add(item);
            else if (now is not null)
                still.Add(asServed ? (T)now : item);
        }

        var sent = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in still)
            if (ServedDocuments.IdOf(item) is { } id)
                sent[id] = item;
        try
        {
            if (still.Count > 0)
                await send(still);
        }
        finally
        {
            await CorrectAsync(ids, sent, asServed ? looked : null);
        }
    }

    /// <param name="ids">The documents of the write.</param>
    /// <param name="sent">Those it sent upstream, by id.</param>
    /// <param name="began">As <see cref="OverlappingWrites.CorrectAsync"/> has it.</param>
    private Task CorrectAsync(IReadOnlyCollection<string> ids, Dictionary<string, T> sent, long? began) =>
        served.CorrectAsync(typeof(T), ids, async (id, now) =>
        {
            if (now is not null)
            {
                sent[id] = (T)now;
                await sends.OnUpdatedAsync((T)now, CancellationToken.None);
            }
            else if (sent.Remove(id, out var left))
            {
                await deletion.RemoveAcceptedAsync(left, served.IsDeletedUpstream(id, began), CancellationToken.None);
            }
        }, began);
}

internal static class OverlappedWriteBackExtensions
{
    /// <summary>
    /// Puts <see cref="OverlappedWriteBack{T}"/> before the write-back sinks of the legacy collections other than
    /// treatments. Call it after the connectors are registered; it does nothing where the Nightscout connector is not.
    /// </summary>
    public static IServiceCollection AddOverlappedWriteBack(this IServiceCollection services) => services
        .AddOverlappedWriteBack<Entry, NightscoutEntryWriteBackSink>()
        .AddOverlappedWriteBack<DeviceStatus, NightscoutDeviceStatusWriteBackSink>()
        .AddOverlappedWriteBack<Activity, NightscoutActivityWriteBackSink>()
        .AddOverlappedWriteBack<Profile, NightscoutProfileWriteBackSink>()
        .AddOverlappedWriteBack<Food, NightscoutFoodWriteBackSink>();

    private static IServiceCollection AddOverlappedWriteBack<T, TSink>(this IServiceCollection services)
        where T : class
        where TSink : class, IDataEventSink<T>, IUpstreamDeletion<T>
    {
        if (services.All(service => service.ServiceType != typeof(TSink)))
            return services;

        services.AddTransient(sp =>
        {
            var sink = sp.GetRequiredService<TSink>();
            return new OverlappedWriteBack<T>(sink, sink, sp.GetRequiredService<ServedDocuments>());
        });
        return services.AddTransient<IUpstreamDeletion<T>>(sp => sp.GetRequiredService<OverlappedWriteBack<T>>());
    }
}
