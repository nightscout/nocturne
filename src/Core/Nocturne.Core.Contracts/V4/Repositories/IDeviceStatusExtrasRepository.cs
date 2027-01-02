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
    /// The rows stored under <paramref name="uploadedIds"/> (<see cref="Models.MongoObjectId.NewRowId"/>) that hold them
    /// against a re-send: the live one of each id, else one a person deleted, or the block it left once erased. A row the caller's history clamp hides is
    /// found too, so it may only decide what is written.
    /// </summary>
    Task<IEnumerable<UploadedStatusExtras>> FindUploadedAsync(
        IReadOnlyCollection<string> uploadedIds, CancellationToken ct = default);

    /// <summary>
    /// Those of <paramref name="uploadedIds"/> that a deleted row is stored under, whoever deleted it, or an erased one
    /// blocks.
    /// </summary>
    Task<IReadOnlySet<string>> GetDeletedUploadedIdsAsync(
        IReadOnlyCollection<string> uploadedIds, CancellationToken ct = default);

    /// <summary>
    /// Stores <paramref name="records"/> as rows already deleted, as <see cref="ILegacyKeyedRepository{TRecord}.StoreDeletedAsync"/>
    /// does. The delete is no person's, so it holds no later upload off.
    /// </summary>
    Task StoreDeletedAsync(IReadOnlyCollection<DeviceStatusExtras> records, CancellationToken ct = default);

    /// <summary>
    /// The deleted extras whose id is <paramref name="id"/>, or falls within the range an uploaded id names
    /// (<see cref="Models.MongoObjectId.TryGetUploadedIdRange"/>).
    /// </summary>
    Task<IReadOnlyList<Models.StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct = default);

    /// <summary>Retrieve <see cref="DeviceStatusExtras"/> records matching any of the given correlation IDs.</summary>
    Task<IEnumerable<DeviceStatusExtras>> GetByCorrelationIdsAsync(IEnumerable<Guid> correlationIds, CancellationToken ct = default);

    /// <summary>
    /// Creates the extras of statuses that wrote no snapshot, but for each that a live row already holds: one with the same
    /// extras at the same timestamp, or the one stored under the id it was uploaded with. Such a status has no other identity
    /// than these, and the look and the insert are one step, so of two uploads at once one is stored. A row the caller's
    /// history clamp hides is found too, so a match may only decide what is written, never be answered.
    /// </summary>
    Task<LoneStatusExtrasWrite> CreateUnlessHeldAsync(
        IReadOnlyList<DeviceStatusExtras> candidates, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// The correlation ids of the <paramref name="candidates"/> whose live row holds something else, in one query. A
    /// row stored before its device or UTC offset was kept does not differ for the lack of it. The row of a status with
    /// no snapshot differs too when the candidate claims its source (<c>StoredDataSourceExtensions</c>).
    /// </summary>
    Task<IEnumerable<Guid>> FindChangedAsync(
        IReadOnlyCollection<DeviceStatusExtras> candidates, CancellationToken ct = default);

    /// <summary>Writes each of <paramref name="models"/> onto the live row of its correlation id, if any, in one save. The row keeps a source the model does not claim.</summary>
    /// <returns>The rows written.</returns>
    Task<IEnumerable<DeviceStatusExtras>> UpdateByCorrelationIdAsync(
        IReadOnlyCollection<DeviceStatusExtras> models, CancellationToken ct = default);

    /// <summary>Writes <paramref name="model"/> onto the live row of its id, which keeps its source; null when there is none.</summary>
    Task<DeviceStatusExtras?> UpdateAsync(DeviceStatusExtras model, CancellationToken ct = default);

    /// <summary>Delete the <see cref="DeviceStatusExtras"/> record(s) with the given correlation ID.</summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteByCorrelationIdAsync(Guid correlationId, CancellationToken ct = default);
}

/// <summary>The extras of a status with no snapshot, stored under the id it was uploaded with.</summary>
/// <param name="UploadedId">The id asked for.</param>
/// <param name="CorrelationId">The correlation id the row is stored under; empty for an erased one.</param>
/// <param name="Live">False for a row a person deleted.</param>
/// <param name="SentUpstream">Whether write-back sent the status to a Nightscout site.</param>
public sealed record UploadedStatusExtras(string UploadedId, Guid CorrelationId, bool Live, bool SentUpstream);

/// <param name="Created">What <see cref="IDeviceStatusExtrasRepository.CreateUnlessHeldAsync"/> stored.</param>
/// <param name="Held">Per candidate, the row that held it, or null.</param>
public sealed record LoneStatusExtrasWrite(BulkWrite<DeviceStatusExtras> Created, IReadOnlyList<DeviceStatusExtras?> Held);
