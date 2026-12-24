using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="MeterGlucose"/> records representing blood glucose readings from a glucose meter
/// as reported by the pump or uploader device (distinct from fingerstick <see cref="BGCheck"/> records entered manually).
/// </summary>
/// <remarks>
/// Meter glucose readings embedded in pump data exports are stored here; they are not the same as
/// standalone BG checks submitted through the V1/V4 API. See <see cref="IBGCheckRepository"/> for those.
/// </remarks>
/// <seealso cref="MeterGlucose"/>
/// <seealso cref="IBGCheckRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IMeterGlucoseRepository : ILegacyKeyedRepository<MeterGlucose>, IDeviceAttributedRepository<MeterGlucose>,
      IMovableRecordRepository<MeterGlucose>
{
    /// <summary>Retrieve a page of <see cref="MeterGlucose"/> records filtered by time range, device, and source.</summary>
    /// <param name="from">Inclusive start of the time window, or <c>null</c> for no lower bound.</param>
    /// <param name="to">Inclusive end of the time window, or <c>null</c> for no upper bound.</param>
    /// <param name="device">Optional device identifier filter.</param>
    /// <param name="source">Optional data source filter.</param>
    /// <param name="limit">Maximum number of records to return (default 100).</param>
    /// <param name="offset">Number of records to skip for pagination (default 0).</param>
    /// <param name="descending">When <c>true</c>, results are ordered newest-first (default).</param>
    new Task<IEnumerable<MeterGlucose>> GetAsync(DateTime? from, DateTime? to, string? device, string? source, int limit = 100, int offset = 0, bool descending = true, CancellationToken ct = default);

    /// <summary>
    /// Upload duplicate probe: the newest stored <see cref="MeterGlucose"/> from the device in
    /// <paramref name="from"/>..<paramref name="to"/>, or <c>null</c>.
    /// </summary>
    /// <param name="device">Device identifier to match, or <c>null</c> for any device.</param>
    /// <param name="from">Inclusive start of the time range.</param>
    /// <param name="to">Exclusive end of the time range.</param>
    Task<MeterGlucose?> FindStoredDuplicateAsync(
        string? device, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>Retrieve all <see cref="MeterGlucose"/> records sharing the same correlation identifier.</summary>
    /// <param name="correlationId">Correlation ID linking related records.</param>
    Task<IEnumerable<MeterGlucose>> GetByCorrelationIdAsync(Guid correlationId, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the timestamp of the most recently stored <see cref="MeterGlucose"/> reading, optionally scoped to a data source.
    /// </summary>
    /// <param name="source">Optional data source filter. Pass <c>null</c> to search across all sources.</param>
    /// <returns>The latest reading timestamp, or <c>null</c> if none is at or before <paramref name="notAfter"/>.</returns>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="ct">Cancels the read.</param>
    Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default);

    /// <summary>
    /// Retrieve the timestamp of the oldest stored <see cref="MeterGlucose"/> reading, optionally scoped to a data source.
    /// </summary>
    /// <param name="source">Optional data source filter. Pass <c>null</c> to search across all sources.</param>
    /// <returns>The oldest reading timestamp, or <c>null</c> if no records exist.</returns>
    Task<DateTime?> GetOldestTimestampAsync(string? source = null, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes every <see cref="MeterGlucose"/> record <paramref name="selector"/> names, under its
    /// <see cref="RecordSelector.Scope"/>.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteAsync(RecordSelector selector, WriteOrigin origin, CancellationToken ct = default);

    /// <param name="from">Inclusive start, or <c>null</c> for no lower bound.</param>
    /// <param name="to">Inclusive end, or <c>null</c> for no upper bound.</param>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteByTimeRangeAsync(DateTime? from, DateTime? to, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>Soft-deletes every <see cref="MeterGlucose"/> record whose time is one of <paramref name="instants"/>, at least one.</summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteAtInstantsAsync(IReadOnlyCollection<DateTime> instants, WriteOrigin origin, CancellationToken ct = default);
}
