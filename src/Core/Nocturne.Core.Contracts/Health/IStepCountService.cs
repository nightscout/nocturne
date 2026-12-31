using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Health;

/// <summary>
/// Domain service for step count record operations with WebSocket broadcasting
/// </summary>
public interface IStepCountService
{
    /// <summary>
    /// Get step count records with optional pagination, newest first. <paramref name="from"/> and
    /// <paramref name="to"/> are inclusive bounds on the timestamp, or null for none. Each day shows one source
    /// (<see cref="HealthSourceOrder"/>), here and in every other read of a period but
    /// <see cref="GetStoredStepCountsAsync"/>.
    /// </summary>
    Task<IEnumerable<StepCount>> GetStepCountsAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    );

    /// <summary><see cref="GetStepCountsAsync"/> with the records of every source, as uploaded: a sum over them can count a day twice.</summary>
    Task<IEnumerable<StepCount>> GetStoredStepCountsAsync(
        int count,
        int skip,
        DateTime? from,
        DateTime? to,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The number of records in <c>[from, to]</c>, a <see langword="null"/> bound being none: of every source when
    /// <paramref name="everySource"/> is set, else those <see cref="GetStepCountsAsync"/> reads.
    /// </summary>
    Task<int> CountStepCountsAsync(DateTime? from, DateTime? to, bool everySource, CancellationToken cancellationToken = default);

    /// <summary><see cref="GetStepCountsByDateRangeAsync"/> with the records of every source, as <see cref="GetStoredStepCountsAsync"/>.</summary>
    Task<IEnumerable<StepCount>> GetStoredStepCountsByDateRangeAsync(
        DateTime from,
        DateTime to,
        int count,
        int skip,
        CancellationToken cancellationToken = default
    );

    /// <returns>
    /// The step count records from <paramref name="from"/> (inclusive) to <paramref name="to"/>
    /// (exclusive), ordered by timestamp ascending; every one of them when <paramref name="count"/> is
    /// null.
    /// </returns>
    Task<IEnumerable<StepCount>> GetStepCountsByDateRangeAsync(
        DateTime from,
        DateTime to,
        int? count = null,
        int skip = 0,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the latest step count timestamp written by <paramref name="source"/> (a connector's resume
    /// watermark), or <c>null</c> when that source has written none at or before
    /// <paramref name="notAfter"/> (<see cref="DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    Task<DateTime?> GetLatestTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default
    );

    /// <returns>Step count record if found, null otherwise</returns>
    Task<StepCount?> GetStepCountByIdAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Create new step count records with WebSocket broadcasting.
    /// A <see cref="WriteOrigin.Backfill"/> create is not broadcast.
    /// </summary>
    /// <returns>Created records with assigned IDs</returns>
    Task<IEnumerable<StepCount>> CreateStepCountsAsync(
        IEnumerable<StepCount> stepCounts,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Update an existing step count record with WebSocket broadcasting
    /// </summary>
    /// <returns>Updated record if successful, null otherwise</returns>
    Task<StepCount?> UpdateStepCountAsync(
        string id,
        StepCount stepCount,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delete a step count record with WebSocket broadcasting
    /// </summary>
    /// <returns>True if deleted successfully, false otherwise</returns>
    Task<bool> DeleteStepCountAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes the live step counts of <paramref name="source"/> under <paramref name="ids"/>, which it deleted, as a
    /// system delete, so a later sync may store them again.
    /// </summary>
    /// <returns>How many were deleted.</returns>
    Task<int> WithdrawAsync(string source, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);
}
