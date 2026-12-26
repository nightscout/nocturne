using Nocturne.API.Services.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// <see cref="IDataEventSink{T}"/> implementation for <see cref="Treatment"/> that forwards
/// write lifecycle events (created, updated, deleted) to <see cref="ISignalRBroadcastService"/>
/// as real-time storage events in the <c>treatments</c> collection group.
/// </summary>
/// <remarks>
/// This sink does not perform cache invalidation or V4 decomposition: the repositories clear the
/// legacy read caches (<see cref="Nocturne.Core.Contracts.V4.ILegacyReadCacheInvalidation"/>), and
/// <see cref="TreatmentReadService"/> decomposes.
/// </remarks>
/// <seealso cref="IDataEventSink{T}"/>
/// <seealso cref="ISignalRBroadcastService"/>
/// <seealso cref="TreatmentService"/>
internal class SignalRTreatmentEventSink : IDataEventSink<Treatment>
{
    private readonly ISignalRBroadcastService _broadcast;
    private const string Collection = "treatments";

    /// <summary>
    /// Initializes a new instance of <see cref="SignalRTreatmentEventSink"/>.
    /// </summary>
    /// <param name="broadcast">The SignalR broadcast service for real-time event delivery.</param>
    public SignalRTreatmentEventSink(ISignalRBroadcastService broadcast)
    {
        _broadcast = broadcast;
    }

    /// <inheritdoc />
    /// <remarks>
    /// A v1 client appends every created document, even one whose id it holds, and drops an update of an
    /// id it does not hold.
    /// </remarks>
    public async Task OnServedChangedAsync(
        IReadOnlyList<Treatment> created, IReadOnlyList<Treatment> updated, IReadOnlyList<Treatment> removed,
        CancellationToken ct)
    {
        foreach (var treatment in removed)
            await _broadcast.BroadcastStorageDeleteAsync(
                Collection, new StorageDeleteEvent(Collection, treatment.Id, treatment) { WithheldFromV3 = treatment.WithheldFromLoops });

        foreach (var treatment in created)
            await _broadcast.BroadcastStorageCreateAsync(Collection, Event(treatment));

        foreach (var treatment in updated)
            await _broadcast.BroadcastStorageUpdateAsync(Collection, Event(treatment));
    }

    /// <inheritdoc />
    /// <remarks>LoopFollow reads its treatments again when it is told that the collection changed.</remarks>
    public Task OnBulkDeletedAsync(long deletedCount, CancellationToken ct = default) =>
        _broadcast.BroadcastStorageDeleteAsync(Collection, new StorageBulkDeleteEvent(Collection, deletedCount));

    private static StorageDocumentEvent Event(Treatment treatment) =>
        new(Collection, treatment) { WithheldFromV3 = treatment.WithheldFromLoops };
}
