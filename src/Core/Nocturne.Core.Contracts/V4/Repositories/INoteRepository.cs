using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="Note"/> records representing free-text annotations
/// entered by the user at a point in time.
/// </summary>
/// <remarks>
/// Notes are projected from legacy Nightscout treatment records of type <c>Note</c> as well as
/// created natively through the V4 API.
/// </remarks>
/// <seealso cref="Note"/>
/// <seealso cref="IV4Repository{T}"/>
public interface INoteRepository : ILegacyKeyedRepository<Note>, ISyncKeyedRepository<Note>, IRepeatableCreateRepository<Note>, IPersonEditedRepository
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<Note>> GetAsync(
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
    /// Delete <see cref="Note"/> records matching the given data source and sync identifier (the uploading system's
    /// own, such as a UUID).
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteBySyncIdentifierAsync(string dataSource, string syncIdentifier, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the timestamp of the most recently stored <see cref="Note"/> whose time no person changed, optionally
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

    /// <summary>Retrieve all <see cref="Note"/> records sharing the same correlation identifier.</summary>
    Task<IEnumerable<Note>> GetByCorrelationIdAsync(
        Guid correlationId,
        CancellationToken ct = default
    );

    /// <summary>
    /// The newest notes with a text in the window, bounds inclusive, newest first, each with whether it stands alone.
    /// </summary>
    Task<IReadOnlyList<ChartNote>> GetForChartAsync(DateTime from, DateTime to, int limit, CancellationToken ct = default);

    /// <summary>
    /// The notes whose text holds each word of <paramref name="text"/>, in any case and order, newest first. All notes
    /// with a text when it is blank.
    /// </summary>
    Task<IReadOnlyList<Note>> SearchAsync(string? text, int limit, int offset, CancellationToken ct = default);

    /// <summary>How many notes <see cref="SearchAsync"/> finds.</summary>
    Task<int> CountSearchAsync(string? text, CancellationToken ct = default);
}

/// <summary>A note of the chart.</summary>
/// <param name="Note">The note.</param>
/// <param name="StandsAlone">
/// Whether nothing else on the chart was entered or uploaded with it: no dose, BG check, device event, temp basal,
/// state span or profile switch.
/// </param>
public sealed record ChartNote(Note Note, bool StandsAlone);
