using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// A stored row a move takes a reading from, which only the repository that stores it can make
/// (<see cref="IMovableRecordRepository{T}.Retirement"/>) and only the one the reading moves to can use.
/// </summary>
public interface IRecordRetirement;

/// <summary>
/// A repository of one type of reading, between which an edit that changes a reading's type moves it. The rows it
/// moves from are retired and the reading is written in one transaction, so a failure leaves it as it was.
/// </summary>
/// <typeparam name="T">The reading's type.</typeparam>
public interface IMovableRecordRepository<T> where T : class, IV4Record
{
    /// <summary>The retirement of the row <paramref name="id"/>, for a move to another type's repository.</summary>
    IRecordRetirement Retirement(Guid id);

    /// <summary>
    /// Writes <paramref name="record"/>, over the row <paramref name="onto"/> when one is given and else by its legacy
    /// id, and retires <paramref name="from"/> as the system, so the id blocks no upload. Clients are told of each
    /// retirement before the reading.
    /// </summary>
    /// <returns>
    /// The reading written; or none, counted in <see cref="BulkWrite{T}.SkippedDeleted"/> and with nothing retired,
    /// when a person deleted one of <paramref name="from"/> meanwhile or deleted the reading's id here.
    /// </returns>
    Task<BulkWrite<T>> MoveHereAsync(
        T record, Guid? onto, IReadOnlyList<IRecordRetirement> from, WriteOrigin origin, CancellationToken ct = default);
}
