using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.Infrastructure.Data.Abstractions;

/// <summary>
/// The tenant's consumable lock, which writers that create a tracker for a piece of hardware take in
/// turn, so each finds what the one before it created.
/// </summary>
public interface ITrackerConsumableLock
{
    /// <summary>
    /// Runs <paramref name="work"/> in one transaction holding the lock. <paramref name="work"/> is
    /// handed a tracker repository and the unit of work of that transaction, for writers that must
    /// commit with it.
    /// </summary>
    /// <remarks>
    /// <paramref name="work"/> can run more than once when the store retries a transient failure. It
    /// must re-check under the lock what it read, and a commit that reported failure is judged by the
    /// transaction (<see cref="DbUnitOfWork.CommitJudgedByCommitAsync{T}"/>).
    /// </remarks>
    /// <param name="work">The writes to make, given the tracker repository and unit of work of the locked transaction.</param>
    /// <param name="standsWithoutCheck">
    /// Whether the result is one a replay would return again, such as an attempt that found nothing to
    /// create, so it stands without asking whether the commit landed.
    /// </param>
    /// <param name="cancellationToken">Stops the wait for the lock and the work.</param>
    Task<T> ExecuteAsync<T>(
        Func<ITrackerRepository, DbUnitOfWork, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken cancellationToken = default);
}
