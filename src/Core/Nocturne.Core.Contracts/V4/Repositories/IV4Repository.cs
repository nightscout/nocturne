using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

// All mutating methods carry a required WriteOrigin (no default): the repository chokepoint uses it to
// decide whether the write is a live event to broadcast or a backfill import to keep silent.

/// <summary>
/// Generic CRUD repository contract for all V4 <see cref="IV4Record"/> entity types.
/// </summary>
/// <typeparam name="T">The V4 record type stored by this repository. Must implement <see cref="IV4Record"/>.</typeparam>
/// <remarks>
/// All V4 repositories extend this interface. Each concrete repository may add domain-specific
/// query methods (e.g., <c>GetByLegacyIdAsync</c>, <c>BulkCreateAsync</c>) beyond the standard CRUD set.
/// </remarks>
/// <seealso cref="IV4Record"/>
public interface IV4Repository<T> where T : class, IV4Record
{
    /// <summary>
    /// A page of the records in [<paramref name="from"/>, <paramref name="to"/>], where a null bound is open,
    /// newest first when <paramref name="descending"/> is <c>true</c> and otherwise oldest first. A null
    /// <paramref name="device"/> or <paramref name="source"/> (such as a connector name) filters nothing.
    /// </summary>
    Task<IEnumerable<T>> GetAsync(DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending, CancellationToken ct = default);

    /// <summary>
    /// Retrieve a single record by its UUID v7 identifier.
    /// </summary>
    /// <returns>The record, or <c>null</c> if not found.</returns>
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>The records <see cref="GetByIdAsync"/> finds for each of <paramref name="ids"/>, in one read.</summary>
    Task<IReadOnlyList<T>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the first record whose UUID falls within <c>[low, high]</c>. Used to resolve a
    /// 24-hex Mongo ObjectId (the first 24 hex of a UUID, emitted on the legacy API) back to its
    /// record via a uuid prefix range. Postgres orders <c>uuid</c> byte-wise, so the range selects
    /// exactly the UUIDs sharing that hex prefix: from the ObjectId followed by <c>00000000</c> to the
    /// ObjectId followed by <c>ffffffff</c>.
    /// </summary>
    /// <returns>The matching record, or <c>null</c>.</returns>
    Task<T?> GetByGuidRangeAsync(Guid low, Guid high, CancellationToken ct = default);

    /// <summary>
    /// Persist a new record and return the saved entity with any server-assigned fields populated.
    /// </summary>
    /// <returns>The created record as persisted.</returns>
    /// <exception cref="RecreationBlockedException">
    /// The record's external identity — its (DataSource, SyncIdentifier) or its LegacyId — is
    /// already held by a stored row, so re-creating it is refused.
    /// </exception>
    Task<T> CreateAsync(T model, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Replace an existing record identified by <paramref name="id"/> with the supplied data.
    /// </summary>
    /// <returns>The updated record as persisted.</returns>
    Task<T> UpdateAsync(Guid id, T model, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Delete the record with the given identifier, and every other source's copy deduplication
    /// linked it to, unless the record type keeps them (a device change the other copies still
    /// stand for).
    /// </summary>
    Task DeleteAsync(Guid id, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Restore a soft-deleted record by clearing its DeletedAt timestamp.
    /// </summary>
    /// <returns>The restored record.</returns>
    /// <exception cref="KeyNotFoundException">If no soft-deleted record with the given ID exists.</exception>
    /// <exception cref="RecreationBlockedException">
    /// A live record already holds a unique key the restored one would take, so it stays deleted.
    /// </exception>
    Task<T> RestoreAsync(Guid id, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Restore multiple soft-deleted records by clearing their DeletedAt timestamps.
    /// </summary>
    /// <returns>
    /// The restored records (only those that were actually soft-deleted), and the ids left deleted
    /// per <see cref="BulkRestoreResult{T}.Conflicts"/>.
    /// </returns>
    Task<BulkRestoreResult<T>> BulkRestoreAsync(IEnumerable<Guid> ids, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Retrieve soft-deleted records for the "trash" view, ordered by deletion date (newest first).
    /// </summary>
    Task<IEnumerable<T>> GetDeletedAsync(int limit, int offset, CancellationToken ct = default);

    /// <summary>
    /// Count soft-deleted records.
    /// </summary>
    /// <returns>Number of soft-deleted records.</returns>
    Task<int> CountDeletedAsync(CancellationToken ct = default);

    /// <summary>
    /// Count the records <see cref="GetAsync"/> pages through for the same filters.
    /// </summary>
    Task<int> CountAsync(DateTime? from, DateTime? to, string? device, string? source, CancellationToken ct = default);
}
