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
    /// Get <see cref="Activity"/> records with optional filtering and pagination, every one as uploaded: this is the
    /// legacy read, whose client expects what it sent. <see cref="GetShownActivitiesAsync"/> is the read of the other clients.
    /// </summary>
    /// <param name="categories">
    /// Read scopes of the categories to return, one per storage. A record of any other category is
    /// left out before the find and the page are applied, so neither tells that it exists.
    /// </param>
    /// <param name="find">
    /// Optional MongoDB-style query filter string (e.g., <c>find[type][$eq]=exercise</c>). Bounds on
    /// <c>created_at</c> narrow each source's read; any other condition is evaluated per record.
    /// </param>
    /// <param name="count">Maximum number of records to return.</param>
    /// <param name="skip">Number of records to skip for pagination.</param>
    /// <param name="from">Earliest start to include, inclusive. Narrows the find's own lower bound.</param>
    /// <param name="to">Latest start to include, inclusive. Narrows the find's own upper bound.</param>
    /// <param name="cancellationToken">Stops the reads.</param>
    /// <returns>Collection of <see cref="Activity"/> records matching the filter criteria.</returns>
    Task<IEnumerable<Activity>> GetActivitiesAsync(
        IReadOnlySet<string> categories,
        string? find = null,
        int? count = null,
        int? skip = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The records that started from <paramref name="from"/> to <paramref name="to"/>, both inclusive, newest first, with
    /// the heart rates and step counts of one source a day (<see cref="HealthSourceOrder"/>), of
    /// <paramref name="categories"/> alone as in <see cref="GetActivitiesAsync"/>.
    /// </summary>
    Task<IEnumerable<Activity>> GetShownActivitiesAsync(
        IReadOnlySet<string> categories, int count, int skip, DateTime? from, DateTime? to, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetActivitiesAsync"/> with the oldest record first. The sources page newest first, so
    /// this reads the whole window.
    /// </summary>
    /// <exception cref="InputRefusedException">The window holds more records than one read may load.</exception>
    Task<IEnumerable<Activity>> GetOldestActivitiesAsync(
        IReadOnlySet<string> categories, string? find, int count, int skip, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the latest activity timestamp written by <paramref name="source"/> across the decomposed
    /// destinations (StateSpans, HeartRate, StepCount) — a connector's resume watermark — or <c>null</c>
    /// when that source has written no activity record at or before <paramref name="notAfter"/>
    /// (<see cref="DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    /// <remarks>
    /// Sleep sessions are excluded: their <c>Source</c> is a device vendor (Apple, Oura, …), not a
    /// connector, so they cannot be scoped. That can only under-report the watermark, costing an
    /// idempotent re-fetch; over-reporting would skip a window outright.
    /// </remarks>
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
    /// <returns>Created <see cref="Activity"/> records with assigned IDs.</returns>
    Task<BulkWrite<Activity>> CreateActivitiesAsync(
        IEnumerable<Activity> activities,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Update an existing <see cref="Activity"/> record with WebSocket broadcasting.
    /// </summary>
    /// <remarks>Broadcasts a storage-update event via SignalR after persistence. Sleep is stored when nothing is found.</remarks>
    /// <returns>The updated <see cref="Activity"/> if successful; <c>null</c> if not found.</returns>
    /// <exception cref="Nocturne.Core.Contracts.V4.Repositories.RecreationBlockedException">
    /// The activity is sleep and the user deleted the sleep <paramref name="id"/> names, whatever recorded it.
    /// </exception>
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
    /// Count <see cref="Activity"/> records across all decomposed sources (StateSpans, HeartRate,
    /// StepCount). <paramref name="find"/> is an optional MongoDB-style query filter.
    /// </summary>
    Task<long> CountActivitiesAsync(
        string? find = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Count the records <see cref="GetShownActivitiesAsync"/> serves in each of <paramref name="categories"/>,
    /// keyed by the same read scope the activity decomposer's <c>RequiredReadScope</c> returns for records
    /// from that storage. A storage not named is not queried at all, and a name this service does not
    /// recognize yields no entry.
    /// </summary>
    /// <param name="categories">The sources to count, named by their read scope.</param>
    /// <param name="from">Earliest start to count, inclusive.</param>
    /// <param name="to">Latest start to count, inclusive.</param>
    /// <param name="cancellationToken">Stops the count.</param>
    Task<IReadOnlyDictionary<string, long>> CountActivitiesByCategoryAsync(
        IReadOnlySet<string> categories,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    );
}
