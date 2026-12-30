using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Health;

/// <summary>
/// Domain service for heart rate record operations with WebSocket broadcasting
/// </summary>
public interface IHeartRateService
{
    /// <summary>
    /// Get heart rate records with optional pagination, newest first. <paramref name="from"/> and
    /// <paramref name="to"/> are inclusive bounds on the timestamp, or null for none. Each day shows one source
    /// (<see cref="HealthSourceOrder"/>), here and in every other read of a period but
    /// <see cref="GetStoredHeartRatesAsync"/>.
    /// </summary>
    Task<IEnumerable<HeartRate>> GetHeartRatesAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    );

    /// <summary><see cref="GetHeartRatesAsync"/> with the records of every source, as uploaded: a sum over them can count a day twice.</summary>
    Task<IEnumerable<HeartRate>> GetStoredHeartRatesAsync(
        int count,
        int skip,
        DateTime? from,
        DateTime? to,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The number of records in <c>[from, to]</c>, a <see langword="null"/> bound being none: of every source when
    /// <paramref name="everySource"/> is set, else those <see cref="GetHeartRatesAsync"/> reads.
    /// </summary>
    Task<int> CountHeartRatesAsync(DateTime? from, DateTime? to, bool everySource, CancellationToken cancellationToken = default);

    /// <summary><see cref="GetHeartRatesByDateRangeAsync"/> with the records of every source, as <see cref="GetStoredHeartRatesAsync"/>.</summary>
    Task<IEnumerable<HeartRate>> GetStoredHeartRatesByDateRangeAsync(
        DateTime from,
        DateTime to,
        int count,
        int skip,
        CancellationToken cancellationToken = default
    );

    /// <returns>
    /// The heart rate records from <paramref name="from"/> (inclusive) to <paramref name="to"/>
    /// (exclusive), ordered by timestamp ascending; every one of them when <paramref name="count"/> is
    /// null.
    /// </returns>
    Task<IEnumerable<HeartRate>> GetHeartRatesByDateRangeAsync(
        DateTime from,
        DateTime to,
        int? count = null,
        int skip = 0,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get one averaged reading per UTC minute from <paramref name="from"/> (inclusive) to
    /// <paramref name="to"/> (exclusive).
    /// </summary>
    /// <remarks>
    /// This is a presentation query for high-volume reports. It never changes or deletes the
    /// raw heart-rate records; callers that need the original measurements should use
    /// <see cref="GetHeartRatesByDateRangeAsync"/> instead.
    /// </remarks>
    /// <returns>Chronologically ordered minute averages</returns>
    Task<IEnumerable<HeartRate>> GetHeartRateMinuteAveragesByDateRangeAsync(
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the latest heart rate timestamp written by <paramref name="source"/> (a connector's resume
    /// watermark), or <c>null</c> when that source has written none at or before
    /// <paramref name="notAfter"/> (<see cref="DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    Task<DateTime?> GetLatestTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default
    );

    /// <returns>Heart rate record if found, null otherwise</returns>
    Task<HeartRate?> GetHeartRateByIdAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Create new heart rate records with WebSocket broadcasting.
    /// A <see cref="WriteOrigin.Backfill"/> create is not broadcast.
    /// </summary>
    /// <returns>Created records with assigned IDs</returns>
    Task<IEnumerable<HeartRate>> CreateHeartRatesAsync(
        IEnumerable<HeartRate> heartRates,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Update an existing heart rate record with WebSocket broadcasting
    /// </summary>
    /// <returns>Updated record if successful, null otherwise</returns>
    Task<HeartRate?> UpdateHeartRateAsync(
        string id,
        HeartRate heartRate,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delete a heart rate record with WebSocket broadcasting
    /// </summary>
    /// <returns>True if deleted successfully, false otherwise</returns>
    Task<bool> DeleteHeartRateAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes the live heart rates of <paramref name="source"/> under <paramref name="ids"/>, which it deleted, as a
    /// system delete, so a later sync may store them again.
    /// </summary>
    /// <returns>How many were deleted.</returns>
    Task<int> WithdrawAsync(string source, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);
}
