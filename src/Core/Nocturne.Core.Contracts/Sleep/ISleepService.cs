using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Sleep;

/// <summary>
/// Domain service for <see cref="SleepSession"/> lifecycle operations.
/// Sleep sessions represent time-bounded sleep periods recorded by wearables
/// or health platforms.
/// </summary>
/// <seealso cref="SleepSession"/>
/// <seealso cref="SleepSessionType"/>
/// <seealso cref="SleepSource"/>
/// <seealso cref="Nocturne.Core.Contracts.Repositories.ISleepSessionRepository"/>
public interface ISleepService
{
    /// <summary>
    /// Queries sleep sessions with optional filtering by time range, type, and source.
    /// </summary>
    Task<IEnumerable<SleepSession>> GetSessionsAsync(
        DateTime? from = null,
        DateTime? to = null,
        SleepSessionType? type = null,
        SleepSource? source = null,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        bool includeStages = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts sleep sessions matching the specified filters.
    /// </summary>
    Task<int> CountSessionsAsync(
        DateTime? from = null,
        DateTime? to = null,
        SleepSessionType? type = null,
        SleepSource? source = null,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Repositories.ISleepSessionRepository.CountSessionsStartingInAsync"/>
    Task<int> CountSessionsStartingInAsync(DateTime? from, DateTime? to, CancellationToken cancellationToken = default);

    Task<SleepSession?> GetSessionByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Repositories.ISleepSessionRepository.GetSessionBySourceRecordAsync"/>
    Task<SleepSession?> GetSessionBySourceRecordAsync(
        SleepSource source, string originalId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or updates a sleep session, matched by its identifier or original ID.
    /// </summary>
    /// <exception cref="V4.Repositories.RecreationBlockedException">
    /// The session matches one the user deleted, which a re-upload never brings back.
    /// </exception>
    Task<SleepSession> UpsertSessionAsync(SleepSession session, CancellationToken cancellationToken = default);

    /// <exception cref="V4.Repositories.RecreationBlockedException">
    /// The update moves the session onto a source and original ID that another live session, or one
    /// the user deleted, holds.
    /// </exception>
    Task<SleepSession?> UpdateSessionAsync(Guid id, SleepSession session, CancellationToken cancellationToken = default);

    Task<bool> DeleteSessionAsync(Guid id, CancellationToken cancellationToken = default);
}
