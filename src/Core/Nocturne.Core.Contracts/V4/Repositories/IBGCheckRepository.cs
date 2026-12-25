using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="BGCheck"/> records representing fingerstick blood glucose meter readings.
/// </summary>
/// <remarks>
/// BG checks are used to supplement or calibrate continuous glucose monitor data.
/// </remarks>
/// <seealso cref="BGCheck"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IBGCheckRepository : ILegacyKeyedRepository<BGCheck>, ISyncKeyedRepository<BGCheck>, IRepeatableCreateRepository<BGCheck>, IPersonEditedRepository
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<BGCheck>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        CancellationToken ct = default
    );

    /// <summary>
    /// Retrieve the timestamp of the most recently stored <see cref="BGCheck"/> whose time no person changed, optionally
    /// scoped to a data source.
    /// </summary>
    /// <remarks>
    /// Used by connectors to resume per-source sync without re-fetching already-stored data. When a person moved
    /// every record of the source, <see cref="IPersonEditedRepository.GetMovedResumePointAsync"/> stands in.
    /// </remarks>
    /// <param name="source">Optional data source filter. Pass <c>null</c> to search across all sources.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>Retrieve all <see cref="BGCheck"/> records sharing the same correlation identifier.</summary>
    Task<IEnumerable<BGCheck>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default
    );
}
