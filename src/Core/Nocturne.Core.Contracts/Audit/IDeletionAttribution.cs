namespace Nocturne.Core.Contracts.Audit;

/// <summary>Who soft-deleted stored rows: a system actor (a connector, a job) or anyone else.</summary>
public interface IDeletionAttribution
{
    /// <summary>
    /// The soft-deleted rows among <paramref name="ids"/> of <paramref name="table"/> that a system actor
    /// deleted, each with the time its <paramref name="timeColumn"/> holds.
    /// </summary>
    /// <remarks>
    /// A system actor writes no mutation audit row, and <c>deleted_by_user</c> is cleared by an
    /// "allow re-import" as well as by a system delete, so the audit log decides. A row is not a system
    /// delete when its <c>deleted_by_user</c> is set, when an audit <c>delete</c> row names it, when a
    /// <c>bulk_delete</c> of its table was recorded within a minute of its deletion, or when an
    /// <c>allow_reimport</c> of its table was recorded after it was deleted.
    /// </remarks>
    /// <param name="table">The table's name, which must be a soft-deletable table of the model.</param>
    /// <param name="timeColumn">The column holding the row's time, which must be a column of that table.</param>
    /// <param name="ids">The rows to judge.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<IReadOnlyDictionary<Guid, DateTime>> SystemDeletedAsync(
        string table, string timeColumn, IReadOnlyCollection<Guid> ids, CancellationToken ct);
}
