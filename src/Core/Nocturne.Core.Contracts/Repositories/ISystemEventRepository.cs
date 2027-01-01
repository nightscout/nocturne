using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// Repository port for <see cref="SystemEvent"/> operations.
/// </summary>
/// <seealso cref="SystemEvent"/>
/// <seealso cref="SystemEventType"/>
/// <seealso cref="SystemEventCategory"/>
public interface ISystemEventRepository
{
    Task<IEnumerable<SystemEvent>> GetSystemEventsAsync(
        SystemEventType? eventType = null,
        SystemEventCategory? category = null,
        long? from = null,
        long? to = null,
        string? source = null,
        int count = 100,
        int skip = 0,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The first <paramref name="limit"/> events in [<paramref name="from"/>, <paramref name="to"/>) Unix milliseconds,
    /// oldest first: a range read from its start, where <see cref="GetSystemEventsAsync"/> pages from the newest.
    /// </summary>
    Task<IReadOnlyList<SystemEvent>> GetInRangeAsync(long from, long to, int limit, CancellationToken cancellationToken = default);

    Task<SystemEvent?> GetSystemEventByIdAsync(
        string id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Create or update a system event (upsert by originalId).
    /// </summary>
    /// <exception cref="RecreationBlockedException">A person deleted the event stored under that id.</exception>
    Task<SystemEvent> UpsertSystemEventAsync(
        SystemEvent systemEvent,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Bulk upsert system events (for connector imports). An event a person deleted is left out.
    /// </summary>
    Task<int> BulkUpsertAsync(
        IEnumerable<SystemEvent> events,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes each of <paramref name="events"/> onto the stored row carrying its original id. An event
    /// no row carries is not written, so this never inserts.
    /// </summary>
    /// <returns>How many rows were written.</returns>
    Task<int> UpdateStoredAsync(
        IEnumerable<SystemEvent> events,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteSystemEventAsync(
        string id,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the events of <paramref name="source"/> under <paramref name="originalIds"/>.</summary>
    /// <returns>How many were deleted.</returns>
    Task<int> DeleteFromSourceAsync(
        string source,
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default);
}
