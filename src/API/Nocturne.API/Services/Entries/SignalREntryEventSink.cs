using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Services.Entries;

/// <summary>
/// <see cref="IDataEventSink{T}"/> implementation for <see cref="Entry"/> that translates
/// write lifecycle events (created, updated, deleted, bulk-deleted) into the legacy <c>entries</c>
/// storage broadcasts of <see cref="ISignalRBroadcastService"/>.
/// </summary>
/// <remarks>
/// The only cache this clears is eHbA1c: the years a written reading reaches (<see cref="OnWrittenAsync"/>),
/// or all of them after a bulk delete. The entry reads are cleared by
/// <see cref="Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation"/>.
/// A reading dated past <see cref="DeviceClockSkew.LatestCredible"/> is left out of the DataHub's <c>dataUpdate</c>,
/// and its storage events carry <see cref="StorageDocumentEvent.BeyondClockSkew"/>, which the bridge reads to leave
/// it out of its category rooms while classic deltas and v3 clients still hear of it.
/// So is one older than <see cref="HistoryClamp.Window"/>, as <c>dataUpdate</c> also reaches members limited to it;
/// everybody else gets such a reading from its storage event.
/// <c>dataUpdate</c> broadcasts are suppressed on single-record updates to avoid duplicate client refreshes.
/// A broadcast does not throw (<see cref="ISignalRBroadcastService"/>), and a failed cache clear is logged,
/// so nothing here fails the write that has already committed.
/// </remarks>
/// <seealso cref="IDataEventSink{T}"/>
/// <seealso cref="EntryService"/>
internal class SignalREntryEventSink : IDataEventSink<Entry>
{
    private readonly ITenantCache _cache;
    private readonly ISignalRBroadcastService _broadcast;
    private readonly TimeProvider _time;
    private readonly ILogger<SignalREntryEventSink> _logger;
    private readonly ServedDocuments? _served;
    private const string CollectionName = "entries";

    /// <summary>
    /// Initializes a new instance of <see cref="SignalREntryEventSink"/>.
    /// </summary>
    /// <param name="cache">The tenant cache whose eHbA1c families a write clears.</param>
    /// <param name="broadcast">Sends the storage events.</param>
    /// <param name="time">The clock the credible bound is read from.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="served">None in tests of one write.</param>
    public SignalREntryEventSink(
        ITenantCache cache,
        ISignalRBroadcastService broadcast,
        TimeProvider time,
        ILogger<SignalREntryEventSink> logger,
        ServedDocuments? served = null)
    {
        _cache = cache;
        _broadcast = broadcast;
        _time = time;
        _logger = logger;
        _served = served;
    }

    public Task OnCreatedAsync(IReadOnlyList<Entry> entries, CancellationToken ct = default) =>
        AnnounceAsync(entries, deleted: null, () => CreateAsync(entries));

    private Task AnnounceAsync(IReadOnlyList<Entry> written, Entry? deleted, Func<Task> send) =>
        _served is null
            ? send()
            : _served.AnnounceAsync(
                typeof(Entry),
                written,
                deleted is null || ServedDocuments.IdOf(deleted) is not { } id ? [] : [(id, deleted)],
                send,
                new DocumentSends(
                    entry => CreateAsync([(Entry)entry]), entry => UpdateAsync((Entry)entry), (_, entry) => DeleteAsync((Entry)entry!)));

    private async Task CreateAsync(IReadOnlyList<Entry> entries)
    {
        var latestCredibleMills = LatestCredibleMills();
        foreach (var entry in entries)
            await _broadcast.BroadcastStorageCreateAsync(CollectionName, StorageEvent(entry, latestCredibleMills));

        var earliestMills = (_time.GetUtcNow() - HistoryClamp.Window).ToUnixTimeMilliseconds();
        var pushed = entries.Where(e => e.Mills >= earliestMills && e.Mills <= latestCredibleMills).ToArray();
        if (pushed.Length > 0)
            await _broadcast.BroadcastDataUpdateAsync(pushed);
    }

    private long LatestCredibleMills() =>
        DeviceClockSkew.LatestCredible(_time.GetUtcNow().UtcDateTime).ToMills();

    private static StorageDocumentEvent StorageEvent(Entry entry, long latestCredibleMills) =>
        new(CollectionName, entry) { BeyondClockSkew = entry.Mills > latestCredibleMills };

    /// <summary>
    /// Clears the eHbA1c years the written readings feed, for every write origin: a completed year's
    /// timeline is cached for weeks, and a backfill or import is the write most likely to land in one.
    /// </summary>
    public async Task OnWrittenAsync(IReadOnlyList<Entry> entries, CancellationToken ct = default)
    {
        var readings = entries
            .Where(e => e.Type is "sgv" or "mbg")
            .Select(e => e.Date)
            .OfType<DateTime>()
            .ToList();
        if (readings.Count == 0)
            return;

        await ClearAsync(DataOverviewService.EHbA1cCacheFamilies(readings), ct);
    }

    public Task OnUpdatedAsync(Entry entry, CancellationToken ct = default) =>
        AnnounceAsync([entry], deleted: null, () => UpdateAsync(entry));

    private Task UpdateAsync(Entry entry) =>
        _broadcast.BroadcastStorageUpdateAsync(CollectionName, StorageEvent(entry, LatestCredibleMills()));

    /// <remarks>
    /// Without the deleted entry nothing is sent: a bulk path that did not read the entry it removed
    /// has no identifier to give.
    /// </remarks>
    public Task OnDeletedAsync(Entry? entry, CancellationToken ct = default) =>
        entry is null ? Task.CompletedTask : AnnounceAsync([], entry, () => DeleteAsync(entry));

    private Task DeleteAsync(Entry entry) =>
        _broadcast.BroadcastStorageDeleteAsync(CollectionName, new StorageDeleteEvent(CollectionName, entry.Id, entry));

    public async Task OnBulkDeletedAsync(long deletedCount, CancellationToken ct = default)
    {
        if (deletedCount <= 0)
            return;

        await ClearAsync([TenantCacheFamily.EHbA1c], ct);
        await _broadcast.BroadcastStorageDeleteAsync(CollectionName, new StorageBulkDeleteEvent(CollectionName, deletedCount));
    }

    /// <remarks>A cache failure must not fail a write that has already committed, so it is logged.</remarks>
    private async Task ClearAsync(IEnumerable<string> families, CancellationToken ct)
    {
        try
        {
            foreach (var family in families)
                await _cache.RemoveFamilyAsync(family, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clear the eHbA1c cache after an entry write");
        }
    }
}
