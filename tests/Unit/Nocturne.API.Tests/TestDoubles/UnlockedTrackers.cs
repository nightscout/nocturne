using Nocturne.Core.Contracts.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Abstractions;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// Hands the work <paramref name="trackers"/> with no transaction, lock or unit of work behind it, for a test over a
/// mocked repository.
/// </summary>
internal sealed class UnlockedTrackers(ITrackerRepository trackers) : ITrackerConsumableLock
{
    public Task<T> ExecuteAsync<T>(
        Func<ITrackerRepository, DbUnitOfWork, CancellationToken, Task<T>> work,
        Func<T, bool> standsWithoutCheck,
        CancellationToken cancellationToken = default) => work(trackers, null!, cancellationToken);
}
