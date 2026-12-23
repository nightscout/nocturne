using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="BasalInjection"/> records representing discrete basal insulin doses.
/// </summary>
/// <remarks>
/// Extends <see cref="ILegacyKeyedRepository{TRecord}"/> with sync-identifier lookup and deletion to support
/// idempotent ingestion of records originating from external data sources.
/// </remarks>
/// <seealso cref="BasalInjection"/>
/// <seealso cref="ILegacyKeyedRepository{TRecord}"/>
public interface IBasalInjectionRepository
    : ILegacyKeyedRepository<BasalInjection>, IDeviceAttributedRepository<BasalInjection>,
      ISyncKeyedRepository<BasalInjection>
{
    /// <summary>Delete <see cref="BasalInjection"/> records matching the given data source and sync identifier.</summary>
    /// <param name="dataSource">The external data source name.</param>
    /// <param name="syncIdentifier">The external sync identifier (e.g., UUID from the uploading system).</param>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Delete only <paramref name="dataSource"/>'s own record under <paramref name="syncIdentifier"/>.
    /// Unlike <see cref="DeleteBySyncIdentifierAsync"/>, which takes every copy deduplication linked
    /// to it, a copy another source reported survives and becomes its group's primary.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> WithdrawBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>Find a single <see cref="BasalInjection"/> matching the given data source and sync identifier.</summary>
    /// <param name="dataSource">The external data source name.</param>
    /// <param name="syncIdentifier">The external sync identifier (e.g., UUID from the uploading system).</param>
    /// <returns>The matching record, or <c>null</c> if not found.</returns>
    Task<BasalInjection?> FindBySyncIdentifierAsync(string dataSource, string syncIdentifier, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the timestamp of the most recently stored <see cref="BasalInjection"/>, optionally scoped to a data source.
    /// </summary>
    /// <remarks>Used by connectors to resume per-source sync without re-fetching already-stored data.</remarks>
    /// <param name="source">Optional data source filter. Pass <c>null</c> to search across all sources.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);
}
