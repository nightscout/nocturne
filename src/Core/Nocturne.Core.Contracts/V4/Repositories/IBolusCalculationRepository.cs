using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="BolusCalculation"/> records that capture bolus wizard inputs and outputs.
/// </summary>
/// <remarks>
/// <see cref="BolusCalculation"/> records are produced by pump bolus wizards and store the
/// carb input, correction factor, and suggested dose. They are distinct from the
/// delivered <see cref="Bolus"/> record itself.
/// </remarks>
/// <seealso cref="BolusCalculation"/>
/// <seealso cref="IBolusRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IBolusCalculationRepository : ILegacyKeyedRepository<BolusCalculation>, IPersonEditedRepository
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<BolusCalculation>> GetAsync(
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
    /// Retrieve the timestamp of the most recently stored <see cref="BolusCalculation"/>, optionally scoped to a data source.
    /// </summary>
    /// <remarks>
    /// Used by connectors to resume per-source sync without re-fetching already-stored data. When a person moved
    /// every record of the source, <see cref="IPersonEditedRepository.GetMovedResumePointAsync"/> stands in.
    /// </remarks>
    /// <param name="source">Optional data source filter. Pass <c>null</c> to search across all sources.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// Retrieve all <see cref="BolusCalculation"/> records sharing the same correlation identifier, which links
    /// related records such as a bolus and its wizard calculation.
    /// </summary>
    Task<IEnumerable<BolusCalculation>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default
    );

    /// <summary>Retrieve all <see cref="BolusCalculation"/> records sharing any of the correlation identifiers.</summary>
    Task<IEnumerable<BolusCalculation>> GetByCorrelationIdsAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );

    /// <summary><see cref="GetByCorrelationIdsAsync"/>, with whether each record is a hidden copy.</summary>
    Task<IEnumerable<CorrelatedRecord<BolusCalculation>>> GetCorrelatedAsync(
        IEnumerable<Guid> correlationIds,
        CancellationToken ct = default
    );
}
