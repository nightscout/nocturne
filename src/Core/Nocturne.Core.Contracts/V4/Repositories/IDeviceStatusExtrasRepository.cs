using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="DeviceStatusExtras"/> records containing uncaptured devicestatus sub-objects.
/// </summary>
/// <remarks>
/// Records are created during devicestatus decomposition and can be queried or deleted by their
/// correlation ID. No write announces itself: no alert or cache reads its writes.
/// </remarks>
public interface IDeviceStatusExtrasRepository : IBulkCreateRepository<DeviceStatusExtras>
{
    /// <summary>Persist a new <see cref="DeviceStatusExtras"/> and return the saved entity.</summary>
    Task<DeviceStatusExtras> CreateAsync(DeviceStatusExtras model, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>The <see cref="DeviceStatusExtras"/> with the given id, or <c>null</c>.</summary>
    Task<DeviceStatusExtras?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// The first <see cref="DeviceStatusExtras"/> whose id falls within <c>[low, high]</c>, as
    /// <see cref="IV4Repository{T}.GetByGuidRangeAsync"/> resolves a 24-hex ObjectId.
    /// </summary>
    Task<DeviceStatusExtras?> GetByGuidRangeAsync(Guid low, Guid high, CancellationToken ct = default);

    /// <summary>
    /// The deleted extras whose id is <paramref name="id"/>, or falls within the range a 24-hex ObjectId
    /// names, as <see cref="GetByIdAsync"/> and <see cref="GetByGuidRangeAsync"/> resolve them.
    /// </summary>
    Task<IReadOnlyList<Models.StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct = default);

    /// <summary>Retrieve <see cref="DeviceStatusExtras"/> records matching any of the given correlation IDs.</summary>
    /// <param name="correlationIds">Correlation IDs to match.</param>
    Task<IEnumerable<DeviceStatusExtras>> GetByCorrelationIdsAsync(IEnumerable<Guid> correlationIds, CancellationToken ct = default);

    /// <summary>
    /// Per candidate, the live row already holding the same extras at the same timestamp, or
    /// <c>null</c>, in one query. A row carries no legacy id, so a re-sent status that wrote no snapshot
    /// is recognised by what it holds. A row the caller's history clamp hides is found too, so a match
    /// may only decide what is written, never be answered.
    /// </summary>
    Task<IReadOnlyList<DeviceStatusExtras?>> FindStoredAsync(
        IReadOnlyList<DeviceStatusExtras> candidates, CancellationToken ct = default);

    /// <summary>Writes <paramref name="model"/> onto the live row of its id; null when there is none.</summary>
    Task<DeviceStatusExtras?> UpdateAsync(DeviceStatusExtras model, CancellationToken ct = default);

    /// <summary>Delete the <see cref="DeviceStatusExtras"/> record(s) with the given correlation ID.</summary>
    /// <param name="correlationId">Correlation ID to match.</param>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteByCorrelationIdAsync(Guid correlationId, CancellationToken ct = default);
}
