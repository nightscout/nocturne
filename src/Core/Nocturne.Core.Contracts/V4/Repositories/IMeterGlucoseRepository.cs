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
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<MeterGlucose>> GetAsync(DateTime? from, DateTime? to, string? device, string? source, int limit = 100, int offset = 0, bool descending = true, CancellationToken ct = default);

    /// <summary>
    /// Upload duplicate probe: the newest stored <see cref="MeterGlucose"/> from <paramref name="device"/>, or from
    /// any device when it is null, in [<paramref name="from"/>, <paramref name="to"/>), or <c>null</c>.
    /// </summary>
    Task<MeterGlucose?> FindStoredDuplicateAsync(
        string? device, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>Retrieve all <see cref="MeterGlucose"/> records sharing the same correlation identifier.</summary>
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
    /// The timestamp of the oldest stored <see cref="MeterGlucose"/> of the data source <paramref name="source"/>,
    /// or of all sources when it is null.
    /// </summary>
    /// <returns>The oldest reading timestamp, or <c>null</c> if no records exist.</returns>
    Task<DateTime?> GetOldestTimestampAsync(string? source = null, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes every <see cref="MeterGlucose"/> record <paramref name="selector"/> names, under its
    /// <see cref="RecordSelector.Scope"/>.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteAsync(RecordSelector selector, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes every <see cref="MeterGlucose"/> in [<paramref name="from"/>, <paramref name="to"/>], where a
    /// null bound is open.
    /// </summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteByTimeRangeAsync(DateTime? from, DateTime? to, WriteOrigin origin, CancellationToken ct = default);

    Task<int> DeleteByClientIdOrTimestampAsync(string clientId, DateTime timestamp, Guid? onlyId, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>Soft-deletes every <see cref="MeterGlucose"/> record whose time is one of <paramref name="instants"/>, at least one.</summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteAtInstantsAsync(IReadOnlyCollection<DateTime> instants, WriteOrigin origin, CancellationToken ct = default);
}
