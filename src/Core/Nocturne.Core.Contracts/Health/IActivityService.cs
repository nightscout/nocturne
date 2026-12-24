using Nocturne.Core.Models;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.Core.Contracts.Health;

/// <summary>
/// Domain service for <see cref="Activity"/> operations with WebSocket broadcasting.
/// </summary>
/// <seealso cref="Activity"/>
/// <seealso cref="IStateSpanService"/>
public interface IActivityService
{
    /// <summary>
    /// Get <see cref="Activity"/> records with optional filtering and pagination.
    /// </summary>
    /// <param name="find">
    /// Optional MongoDB-style query filter string (e.g., <c>find[type][$eq]=exercise</c>). Bounds on
    /// <c>created_at</c> narrow each source's read; any other condition is evaluated per record.
    /// </param>
    /// <param name="count">Maximum number of records to return.</param>
    /// <param name="skip">Number of records to skip for pagination.</param>
    /// <param name="from">Earliest start to include, inclusive. Narrows the find's own lower bound.</param>
    /// <param name="to">Latest start to include, inclusive. Narrows the find's own upper bound.</param>
    /// <returns>Collection of <see cref="Activity"/> records matching the filter criteria.</returns>
    Task<IEnumerable<Activity>> GetActivitiesAsync(
        string? find = null,
        int? count = null,
        int? skip = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="GetActivitiesAsync"/> with the oldest record first. The sources page newest first, so
    /// this reads the whole window.
    /// </summary>
    /// <exception cref="InputRefusedException">The window holds more records than one read may load.</exception>
    Task<IEnumerable<Activity>> GetOldestActivitiesAsync(
        string? find, int count, int skip, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the latest activity timestamp written by <paramref name="source"/> across the
    /// decomposed destinations (StateSpans, HeartRate, StepCount) — a connector's resume
    /// watermark — or <c>null</c> when that source has written no activity record.
    /// </summary>
    /// <remarks>
    /// Sleep sessions are excluded: their <c>Source</c> is a device vendor (Apple, Oura, …), not a
    /// connector, so they cannot be scoped. That can only under-report the watermark, costing an
    /// idempotent re-fetch; over-reporting would skip a window outright.
    /// </remarks>
    /// <param name="source">The data source to scope to.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    Task<DateTime?> GetLatestTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Every stored record <paramref name="id"/> addresses, by primary key or by the client id it
    /// was stored under, in state span, sleep session, heart rate and step count order. One id can
    /// name a record in each storage, and <see cref="DeleteActivityAsync"/> removes all of them, so
    /// a scope gate on an existing record checks every one.
    /// </summary>
    Task<IReadOnlyList<Activity>> GetStoredActivitiesAsync(
        string id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Create new <see cref="Activity"/> records.
    /// </summary>
    /// <remarks>
    /// Broadcasts a storage-create event via SignalR and raises the created data event after
    /// persistence, except for <see cref="WriteOrigin.Backfill"/>, which stores and stays silent.
    /// </remarks>
    /// <param name="activities"><see cref="Activity"/> records to create.</param>
    /// <param name="origin">Whether the write is a live event or a historical import.</param>
    /// <returns>Created <see cref="Activity"/> records with assigned IDs.</returns>
    Task<BulkWrite<Activity>> CreateActivitiesAsync(
        IEnumerable<Activity> activities,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Update an existing <see cref="Activity"/> record with WebSocket broadcasting.
    /// </summary>
    /// <remarks>Broadcasts a storage-update event via SignalR after persistence.</remarks>
    /// <param name="activity">Updated <see cref="Activity"/> data.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    /// <returns>The updated <see cref="Activity"/> if successful; <c>null</c> if not found.</returns>
    Task<Activity?> UpdateActivityAsync(
        string id,
        Activity activity,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Delete every record <see cref="GetStoredActivitiesAsync"/> returns for the id, with WebSocket
    /// broadcasting.
    /// </summary>
    /// <remarks>Broadcasts a storage-delete event via SignalR after persistence.</remarks>
    /// <returns><c>true</c> if deleted successfully; <c>false</c> if not found.</returns>
    Task<bool> DeleteActivityAsync(string id, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Announces activities deleted under <paramref name="ids"/>: a storage-delete event per id over
    /// SignalR, then one delete to the activity event sinks. <see cref="DeleteActivityAsync"/> announces
    /// its own; a delete made around this service announces through this.
    /// </summary>
    Task AnnounceDeletedAsync(IEnumerable<string> ids);

    /// <summary>
    /// Count <see cref="Activity"/> records across all decomposed sources (StateSpans, HeartRate, StepCount).
    /// </summary>
    /// <param name="find">Optional MongoDB-style query filter string.</param>
    /// <returns>Total number of activity records matching the filter.</returns>
    Task<long> CountActivitiesAsync(
        string? find = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Count <see cref="Activity"/> records in each of <paramref name="categories"/>, keyed by the
    /// same read scope the activity decomposer's <c>RequiredReadScope</c> returns for records
    /// from that source. A source not named is not queried at all, and a name this service does not
    /// recognize yields no entry. A find with field filters reads each source up to the cap
    /// <see cref="GetActivitiesAsync"/> applies to the same filter, so its count stops there.
    /// </summary>
    /// <param name="categories">The sources to count, named by their read scope.</param>
    /// <param name="find">Optional MongoDB-style query filter string.</param>
    /// <param name="from">Earliest start to count, inclusive.</param>
    /// <param name="to">Latest start to count, inclusive.</param>
    Task<IReadOnlyDictionary<string, long>> CountActivitiesByCategoryAsync(
        IReadOnlySet<string> categories,
        string? find = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    );
}
