using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// The lookups every <see cref="IProfileScoped"/> record type shares, so the five siblings a legacy
/// <see cref="Nocturne.Core.Models.Profile"/> upload decomposes into can be read and replaced through one generic surface.
/// </summary>
/// <typeparam name="TRecord">The profile-scoped record type stored by this repository.</typeparam>
public interface IProfileScopedRepository<TRecord> : ILegacyKeyedRepository<TRecord>
    where TRecord : class, IV4Record, IProfileScoped
{
    /// <summary>Retrieve all records belonging to a named profile store, newest first.</summary>
    Task<IEnumerable<TRecord>> GetByProfileNameAsync(string profileName, CancellationToken ct = default);

    /// <summary>
    /// Returns the most recent record for the given profile name that was active at-or-before the
    /// specified timestamp.
    /// </summary>
    Task<TRecord?> GetActiveAtAsync(string profileName, DateTime timestamp, CancellationToken ct = default);

    /// <summary>
    /// Retrieve all records sharing the same correlation identifier, which links related records such as those of
    /// one profile upload.
    /// </summary>
    Task<IEnumerable<TRecord>> GetByCorrelationIdAsync(Guid correlationId, CancellationToken ct = default);

    /// <summary>Every record carrying any of <paramref name="correlationIds"/>, in one query.</summary>
    Task<IEnumerable<TRecord>> GetByCorrelationIdsAsync(
        IEnumerable<Guid> correlationIds, CancellationToken ct = default);

    /// <summary>
    /// For each of <paramref name="profileNames"/> that has records, the one
    /// <see cref="GetByProfileNameAsync"/> returns first, in one query.
    /// </summary>
    Task<IEnumerable<TRecord>> GetNewestByProfileNamesAsync(
        IEnumerable<string> profileNames, CancellationToken ct = default);

    /// <summary>Every distinct profile name a live record is filed under.</summary>
    Task<IReadOnlyList<string>> GetProfileNamesAsync(CancellationToken ct = default);

    /// <summary>Every record filed under any of <paramref name="profileNames"/>, in one query.</summary>
    Task<IEnumerable<TRecord>> GetByProfileNamesAsync(
        IEnumerable<string> profileNames, CancellationToken ct = default);

    /// <summary>
    /// Delete all records whose legacy ObjectId starts with <paramref name="prefix"/>, replacing an
    /// entire profile upload atomically during decomposition.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteByLegacyIdPrefixAsync(string prefix, WriteOrigin origin, CancellationToken ct = default);
}
