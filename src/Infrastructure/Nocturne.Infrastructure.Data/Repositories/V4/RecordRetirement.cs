using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// The steps <see cref="V4RepositoryBase{TModel,TEntity}.MoveHereAsync"/> takes for each row a record moves from: the
/// first two in its transaction, the last after its commit. One belongs to a single move.
/// </summary>
internal abstract class RecordRetirement : IRecordRetirement
{
    /// <summary>Holds the row to the commit.</summary>
    /// <returns>Whether the move may go on: false when a person has deleted the row, or it no longer holds what moves.</returns>
    public abstract Task<bool> LockAsync(NocturneDbContext ctx, CancellationToken ct);

    /// <summary>Deletes the row as the system and marks it moved where its type is an <see cref="Entities.IMovedRow"/>.</summary>
    /// <returns>The stamp of the delete, or null when the row was not live.</returns>
    public abstract Task<DateTime?> RetireAsync(NocturneDbContext ctx, CancellationToken ct);

    /// <summary>Announces the delete and the copies it promoted, as any other delete of the row's repository.</summary>
    public abstract Task AnnounceAsync(NocturneDbContext ctx, WriteOrigin origin, CancellationToken ct);
}
