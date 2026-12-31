using Nocturne.API.Authorization;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Uploads;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.DeviceStatuses;

/// <summary>
/// <see cref="IDeviceStatusService"/> over <see cref="IDeviceStatusStore"/> for reads and
/// <see cref="IDeviceStatusDecomposer"/> for writes.
/// </summary>
internal sealed class DeviceStatusService(
    IDeviceStatusStore store,
    IDeviceStatusDecomposer decomposer,
    IRecordChangePublisher changes,
    IDataEventSink<DeviceStatus> events,
    IDocumentProcessingService processing,
    ILogger<DeviceStatusService> logger,
    IRejectedUploadRecorder? rejected = null,
    IUpstreamDeletion<DeviceStatus>? upstreamDeletion = null) : IDeviceStatusService
{
    private const int BulkDeleteLimit = 10_000;

    public Task<IReadOnlyList<DeviceStatus>> GetDeviceStatusesAsync(
        FindQuery find, int count, int skip, CancellationToken cancellationToken,
        bool descending = true, ReadSortField sort = ReadSortField.Time) =>
        store.GetMatchingAsync(find, count, skip, cancellationToken, descending, sort);

    public Task<long> CountDeviceStatusesAsync(FindQuery find, CancellationToken cancellationToken) =>
        store.CountMatchingAsync(find, cancellationToken);

    public Task<DeviceStatus?> GetDeviceStatusByIdAsync(string id, CancellationToken cancellationToken) =>
        store.GetByIdAsync(id, cancellationToken);

    public Task<DeviceStatus?> GetDeviceStatusByUploadedIdAsync(string id, CancellationToken cancellationToken) =>
        store.GetByUploadedIdAsync(id, cancellationToken);

    public Task<IReadOnlyList<StoredTombstone>> GetDeviceStatusTombstonesAsync(
        string id, CancellationToken cancellationToken = default) =>
        store.GetTombstonesAsync(id, cancellationToken);

    public Task<IEnumerable<DeviceStatus>> GetDeviceStatusesModifiedSinceAsync(
        long lastModified, int limit, CancellationToken cancellationToken) =>
        store.GetModifiedSinceAsync(lastModified, limit, cancellationToken);

    public Task SettleServedIdsAsync(IReadOnlyList<DeviceStatus> statuses, CancellationToken cancellationToken) =>
        decomposer.SettleServedIdsAsync(statuses, cancellationToken);

    public bool HasLegacyKeyedSnapshot(DeviceStatus status) => decomposer.HasLegacyKeyedSnapshot(status);

    /// <remarks>
    /// The announcement runs whatever ends the batch, and not on the request's token: a status that was
    /// written stays written when the request is cancelled or the batch fails part-way, and a client that
    /// missed its broadcast, or an upstream that missed its write-back, would never learn of it.
    /// </remarks>
    public async Task<BulkWrite<DeviceStatus>> CreateDeviceStatusesAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source = null, WriteOrigin origin = WriteOrigin.Live,
        CancellationToken cancellationToken = default)
    {
        processing.PurifyDocuments(statuses);
        if (source is null)
            await decomposer.SettleServedIdsAsync(statuses, cancellationToken);
        (statuses, var refused) = await RefuseUnstorableAsync(statuses, source);

        var announce = origin == WriteOrigin.Live;
        var result = new DeviceStatusDecomposition();
        var named = announce ? await ReadInvalidatedAsync(statuses, cancellationToken) : null;
        IReadOnlyList<DeviceStatus> served = [];
        try
        {
            await decomposer.DecomposeBatchAsync(statuses, source, origin, cancellationToken, result);
        }
        finally
        {
            if (announce)
            {
                served = await AnnounceWrittenAsync(statuses, result);
                await AnnounceInvalidatedAsync(result.Invalidated, named!);
            }

            await RecordKeptAsync(result, source);
        }

        List<BulkWriteRejection<DeviceStatus>> later =
        [
            .. statuses.Select((status, index) => (Status: status, Index: index))
                .Where(s => result.Rejected.ContainsKey(s.Status))
                .Select(s => new BulkWriteRejection<DeviceStatus>(s.Index, s.Status, result.Rejected[s.Status])),
        ];
        return new BulkWrite<DeviceStatus>(
            [.. (announce ? served : statuses).Where((_, index) => !result.Rejected.ContainsKey(statuses[index]))], result.SkippedDeleted)
        {
            Invalidated = [.. statuses.Where(result.Invalidated.Contains)],
            Rejected = refused.WithLater(later),
        };
    }

    public async Task<DecompositionResult> ImportDeviceStatusesAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, CancellationToken cancellationToken = default)
    {
        processing.PurifyDocuments(statuses);

        (statuses, var refused) = await RefuseUnstorableAsync(statuses, source);
        var result = await decomposer.DecomposeBatchAsync(statuses, source, WriteOrigin.Backfill, cancellationToken);
        result.RefusedAlone += refused.Count + result.Rejected.Count;
        return result;
    }

    /// <summary>Leaves out the statuses <see cref="UnstorableText"/> refuses and keeps the cause in the rejected uploads.</summary>
    private async Task<(IReadOnlyList<DeviceStatus> Storable, IReadOnlyList<BulkWriteRejection<DeviceStatus>> Refused)>
        RefuseUnstorableAsync(IReadOnlyList<DeviceStatus> statuses, string? source)
    {
        var (storable, refused) = UnstorableText.Split(statuses, ReasonFor);
        await UnstorableText.RecordAsync(refused, r => UnstorableText.Of(r, source), rejected);
        return (storable, refused);
    }

    /// <summary>Shows the owner the statuses for which a stored span was kept. Their uploader is answered as if all of each was stored.</summary>
    private Task RecordKeptAsync(DeviceStatusDecomposition result, string? source) =>
        UnstorableText.RecordAsync(
            [.. result.SpansKept.Select(k => new BulkWriteRejection<DeviceStatus>(0, k.Status, StateSpanWriteScopeGuard.KeptReason(k.Stored)))],
            r => UnstorableText.Of(r, source), rejected);

    /// <summary>A status with neither a snapshot nor an override that opens a span stores no text of its id (<see cref="MongoObjectId.NewRowId"/>).</summary>
    private string? ReasonFor(DeviceStatus status) =>
        UnstorableText.TimeReasonFor(status)
        ?? (decomposer.HasLegacyKeyedSnapshot(status) || status.Override is { Active: true } ? UnstorableText.ReasonFor(status) : null);

    public Task<IReadOnlyList<(DateTime At, Guid Id)>> ImportSeededDeviceStatusesAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, CancellationToken cancellationToken = default)
    {
        processing.PurifyDocuments(statuses);

        return decomposer.ImportSeededAsync(statuses, source, cancellationToken);
    }

    public Task<DateTime> PumpSuspensionWindowStartAsync(
        DateTime from, DateTime through, CancellationToken cancellationToken = default) =>
        decomposer.PumpSuspensionWindowStartAsync(from, through, cancellationToken);

    public Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken cancellationToken = default) =>
        decomposer.GetPumpSuspensionInputsAsync(from, storedAfter, count, cancellationToken);

    public Task<IReadOnlySet<string>> ReplayPumpModesAsync(
        IReadOnlyCollection<Guid> snapshotIds, WriteOrigin origin, bool moveEndsWithStarts = false,
        Nocturne.Core.Contracts.Repositories.PumpFoldSpans? rebuilt = null, CancellationToken cancellationToken = default) =>
        decomposer.ReplayPumpModesAsync(snapshotIds, origin, moveEndsWithStarts, rebuilt, cancellationToken);

    public Task<IReadOnlySet<Guid>> GetPumpModeTransitionsAsync(
        DateTime from, DateTime? storedAfter, DateTime storedThrough, CancellationToken cancellationToken = default) =>
        decomposer.GetPumpModeTransitionsAsync(from, storedAfter, storedThrough, cancellationToken);

    public Task<(DateTime At, TimeSpan Offset)?> FindFirstMisdatedCareLinkClockAsync(
        CancellationToken cancellationToken = default) =>
        decomposer.FindFirstMisdatedCareLinkClockAsync(cancellationToken);

    public Task<((DateTime At, Guid Id)? Last, int Written)> CorrectCareLinkClocksAsync(
        (DateTime At, Guid Id)? after, int count, CancellationToken cancellationToken = default) =>
        decomposer.CorrectCareLinkClocksAsync(after, count, cancellationToken);

    public Task<DeviceStatus?> ReplaceDeviceStatusAsync(
        string id, DeviceStatus status, CancellationToken cancellationToken = default) =>
        ReplaceAsync(id, status, WriteOrigin.Live, cancellationToken);

    public async Task RewriteFromUpstreamAsync(
        IReadOnlyList<DeviceStatus> statuses, WriteOrigin origin, CancellationToken cancellationToken = default)
    {
        processing.PurifyDocuments(statuses);

        foreach (var status in statuses.Where(s => s.Id is { Length: > 0 }))
            await ReplaceAsync(status.Id!, status, origin, cancellationToken);
    }

    /// <remarks>
    /// The id may be only the wire form of the stored one, and the stored snapshots are found by the
    /// stored id.
    /// </remarks>
    private async Task<DeviceStatus?> ReplaceAsync(
        string id, DeviceStatus status, WriteOrigin origin, CancellationToken cancellationToken)
    {
        if (await store.GetByIdAsync(id, cancellationToken) is not { Id: { } storedId } stored)
            return null;

        await UnstorableText.RefuseEditAsync(status, ReasonFor, r => UnstorableText.Of(r, null), rejected);
        // A path can name the status by the whole id it was sent with, which the stored one is a short form of.
        if (!MongoObjectId.IsObjectId(id) && id != stored.AnchorId?.ToString())
            status.Id = id;
        if (await decomposer.ReplaceAsync(storedId, status, origin, cancellationToken, stored.AnchorId) is not { } result)
            return null;
        await RecordKeptAsync(result, source: null);

        if (origin != WriteOrigin.Live)
            return status;

        var updated = await store.GetByIdAsync(status.Id!, cancellationToken) ?? status;

        await PublishAsync(updated: [updated]);
        await events.OnUpdatedAsync(updated, cancellationToken);

        return updated;
    }

    public Task<bool> DeleteDeviceStatusAsync(string id, CancellationToken cancellationToken = default) =>
        DeleteAsync(id, upstreamDeletion, keepsSuspensions: false, cancellationToken);

    public Task<bool> DeleteDeviceStatusHereAsync(string id, CancellationToken cancellationToken = default) =>
        DeleteAsync(id, upstream: null, keepsSuspensions: true, cancellationToken);

    /// <remarks>
    /// The id may be only the wire form of the stored one; the status read under it is also what the
    /// delete announces.
    /// </remarks>
    private async Task<bool> DeleteAsync(
        string id, IUpstreamDeletion<DeviceStatus>? upstream, bool keepsSuspensions, CancellationToken cancellationToken)
    {
        if (await store.GetByIdAsync(id, cancellationToken) is not { Id: { } storedId } deleted
            || await upstream.AroundAsync(
                storedId,
                () => decomposer.DeleteStoredAsync(storedId, WriteOrigin.Live, cancellationToken, deleted.AnchorId, keepsSuspensions),
                count => count > 0,
                cancellationToken) == 0)
            return false;

        await PublishAsync(deleted: [deleted]);
        await events.OnDeletedAsync(deleted, cancellationToken);

        return true;
    }

    public async Task<IReadOnlyList<StoredTombstone>> GetErasableRowsAsync(string id, CancellationToken cancellationToken = default)
    {
        var status = await store.GetTombstonesAsync(id, cancellationToken);
        return [.. status, .. await decomposer.GetErasableOverridesAsync(status, cancellationToken)];
    }

    public async Task<long> DeleteDeviceStatusesAsync(FindQuery find, CancellationToken cancellationToken = default)
    {
        var matching = await store.GetMatchingAsync(find, BulkDeleteLimit, skip: 0, cancellationToken);
        if (matching.Count == BulkDeleteLimit)
            logger.LogWarning(
                "Bulk delete matched the maximum of {Limit} records — results may be truncated", BulkDeleteLimit);

        // A find of one id is a delete of that status, not a cleanup.
        var keepsSuspensions = find.GetEqualityValues("_id") is not { Count: 1 };
        var deleted = new List<DeviceStatus>();
        foreach (var status in matching.Where(s => s.IsValid != false))
        {
            if (!string.IsNullOrEmpty(status.Id)
                && await decomposer.DeleteStoredAsync(status.Id, WriteOrigin.Live, cancellationToken, status.AnchorId, keepsSuspensions) > 0)
                deleted.Add(status);
        }

        long deletedCount = deleted.Count;
        await PublishAsync(deleted: deleted);
        await events.OnBulkDeletedAsync(deletedCount, cancellationToken);

        return deletedCount;
    }

    /// <summary>
    /// Reads each status back as reads serve it, and announces those that wrote a record, which before
    /// the batch resolved its groups is none.
    /// </summary>
    /// <remarks>
    /// Clients hear every one as created. The sinks hear a change to a stored status as an update, since
    /// Nightscout refuses a second create under the same id.
    /// </remarks>
    /// <returns>Every status, as read back or else as given.</returns>
    private async Task<IReadOnlyList<DeviceStatus>> AnnounceWrittenAsync(
        IReadOnlyList<DeviceStatus> statuses, DeviceStatusDecomposition result)
    {
        var served = new List<DeviceStatus>(statuses.Count);
        var announced = new List<DeviceStatus>(statuses.Count);
        var created = new List<DeviceStatus>(statuses.Count);
        var changed = new List<DeviceStatus>();
        var wrote = result.Wrote;
        for (var i = 0; i < statuses.Count; i++)
        {
            var read = await ReadBackAsync(statuses[i].Id)
                ?? await ReadBackAsync(wrote.Count == statuses.Count ? result.RowIdOf(i) : null)
                ?? statuses[i];
            served.Add(read);
            if (wrote.Count != statuses.Count || !wrote[i])
                continue;

            announced.Add(read);
            (result.Stored.Contains(statuses[i]) ? changed : created).Add(read);
        }

        await PublishAsync(created: announced);
        if (created.Count > 0)
            await events.OnCreatedAsync(created, CancellationToken.None);
        foreach (var status in changed)
            await events.OnUpdatedAsync(status, CancellationToken.None);

        return served;
    }

    /// <summary>
    /// The stored status each status sent with <c>isValid: false</c> names, read before the batch
    /// deletes it, as its delete announces it.
    /// </summary>
    private async Task<Dictionary<DeviceStatus, DeviceStatus>> ReadInvalidatedAsync(
        IReadOnlyList<DeviceStatus> statuses, CancellationToken cancellationToken)
    {
        var named = new Dictionary<DeviceStatus, DeviceStatus>(ReferenceEqualityComparer.Instance);
        foreach (var status in statuses.Where(s => s.IsValid == false && !string.IsNullOrEmpty(s.Id)))
        {
            if (await store.GetByUploadedIdAsync(status.Id!, cancellationToken) is { } stored)
                named[status] = stored;
        }

        return named;
    }

    private async Task AnnounceInvalidatedAsync(
        IReadOnlySet<DeviceStatus> invalidated, Dictionary<DeviceStatus, DeviceStatus> named)
    {
        var deleted = new List<DeviceStatus>();
        foreach (var status in invalidated)
        {
            if (!named.TryGetValue(status, out var stored))
                continue;
            stored.IsValid = false;
            deleted.Add(stored);
        }

        await PublishAsync(deleted: deleted);
        foreach (var stored in deleted)
            await events.OnDeletedAsync(stored, CancellationToken.None);
    }

    /// <summary>Publishes the statuses a committed write created, updated or deleted, as reads serve them.</summary>
    /// <remarks>Uncancellable, as <see cref="RecordChangePublisherExtensions.PublishWrittenAsync"/>.</remarks>
    private Task PublishAsync(
        IReadOnlyList<DeviceStatus>? created = null,
        IReadOnlyList<DeviceStatus>? updated = null,
        IReadOnlyList<DeviceStatus>? deleted = null)
    {
        if ((created?.Count ?? 0) + (updated?.Count ?? 0) + (deleted?.Count ?? 0) == 0)
            return Task.CompletedTask;

        return changes.PublishAsync(
            RecordsChanged.Of(WriteOrigin.Live, created, updated, deleted), CancellationToken.None);
    }

    /// <returns>
    /// The status as stored, or <see langword="null"/> when it has no id or could not be read back; the
    /// caller then serves it as given.
    /// </returns>
    private async Task<DeviceStatus?> ReadBackAsync(string? id)
    {
        if (string.IsNullOrEmpty(id))
            return null;

        try
        {
            return await store.GetByUploadedIdAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Created device status {Id} could not be read back", LogText.Sanitize(id));
            return null;
        }
    }
}
