using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// The heart rates and step counts an <see cref="Activity"/> batch decomposes into, written by the id
/// or sync key each record arrives under, and the user tombstones that keep an activity's id from
/// being written again.
/// </summary>
public interface IActivityRecordRepository
{
    /// <summary>
    /// Writes both tables in one save, each record to the row
    /// <see cref="IHealthSeriesRepository{T}.UpsertAsync"/> would write it to. One that changes nothing of its
    /// row is unchanged. Each record carries the batch index it is reported under.
    /// </summary>
    Task<ActivitySeriesWrites> WriteHealthSeriesAsync(
        IReadOnlyList<(int Index, HeartRate Record)> heartRates,
        IReadOnlyList<(int Index, StepCount Record)> stepCounts,
        CancellationToken ct = default);

    /// <summary>
    /// Whether the user deleted the activity stored under <paramref name="id"/>, by its legacy id or
    /// the primary key it derives, as a state span, sleep session, heart rate or step count. A sleep session
    /// counts only when an activity stored it, as for <see cref="IDecomposedActivityKeys"/>.
    /// </summary>
    Task<bool> IsDeletedByUserAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Whether <paramref name="id"/> names a sleep session of any source that the user deleted, and no live
    /// session an activity stored. A save of sleep under it would bring back, as an activity's, the night the
    /// user deleted from a wearable.
    /// </summary>
    Task<bool> IsSleepDeletedByUserAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes the heart rate and the step count stored under <paramref name="legacyId"/> or the
    /// primary key it derives, in one save.
    /// </summary>
    /// <returns>The number of rows deleted.</returns>
    Task<int> DeleteByLegacyIdAsync(string legacyId, CancellationToken ct = default);
}

/// <summary>What <see cref="IActivityRecordRepository.WriteHealthSeriesAsync"/> wrote to each table.</summary>
public sealed record ActivitySeriesWrites(ActivitySeriesWrite<HeartRate> HeartRateWrites, ActivitySeriesWrite<StepCount> StepCountWrites);

/// <summary>One table's records by batch index, each as stored after the save.</summary>
/// <param name="DeletedByUser">The indexes of the records not written because the user deleted them, in batch order.</param>
/// <param name="RefusedMoves">
/// The indexes of the records not written because a writer limited to recent history would move a record stored before it
/// into it, in batch order.
/// </param>
/// <param name="Created">The records inserted.</param>
/// <param name="Updated">The records that changed a stored row, a system-swept tombstone revived included.</param>
/// <param name="Unchanged">The records whose stored row already held the same.</param>
public sealed record ActivitySeriesWrite<T>(
    IReadOnlyList<int> DeletedByUser,
    IReadOnlyList<int> RefusedMoves,
    IReadOnlyList<(int Index, T Record)> Created,
    IReadOnlyList<(int Index, T Record)> Updated,
    IReadOnlyList<(int Index, T Record)> Unchanged);
