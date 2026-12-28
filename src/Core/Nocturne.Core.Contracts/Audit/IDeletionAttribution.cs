namespace Nocturne.Core.Contracts.Audit;

/// <summary>Who soft-deleted a stored row, as far as the row and the mutation audit log can tell.</summary>
public enum DeletionActor
{
    /// <summary>A system actor: a connector, a job, or no actor at all.</summary>
    System,

    /// <summary>A person.</summary>
    Person,

    /// <summary>Either: the audit rows that would tell are older than the log keeps.</summary>
    Unknown,
}

/// <summary>
/// A soft-deleted row: who deleted it, the time its time column holds, when it was deleted, and its data source.
/// <paramref name="TimeByPerson"/> says whether a person set that time, so it says nothing about the source's.
/// </summary>
public sealed record DeletedRow(DeletionActor Actor, DateTime At, DateTime DeletedAt, string? Source, bool TimeByPerson = false);

/// <summary>Who soft-deleted stored rows.</summary>
public interface IDeletionAttribution
{
    /// <summary>The soft-deleted rows among <paramref name="ids"/> of <paramref name="table"/>, each with who deleted it.</summary>
    /// <remarks>
    /// A system actor's delete writes no mutation audit row that names a deleted row, and its
    /// <c>bulk_delete</c> does not say which rows it covered, so a system delete is known only by the absence
    /// of a person's. A row is a person's delete when its <c>deleted_by_user</c> is set, when an audit
    /// <c>delete</c> row names it, when a person's <c>bulk_delete</c> of its table was recorded within a minute of
    /// its deletion, or when an <c>allow_reimport</c> of its table was recorded after it was deleted
    /// (which clears <c>deleted_by_user</c>). Otherwise it is a system delete when it was deleted after
    /// <paramref name="auditedSince"/>, while the log still holds every row a person wrote, and
    /// <see cref="DeletionActor.Unknown"/> when it was deleted before.
    /// </remarks>
    /// <param name="table">The table's name, which must be a soft-deletable table of the model.</param>
    /// <param name="timeColumn">The column holding the row's time, which must be a column of that table.</param>
    /// <param name="ids">The rows to judge.</param>
    /// <param name="auditedSince">
    /// The earliest time from which the tenant's mutation audit log is complete, or null when it is
    /// never purged.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    Task<IReadOnlyDictionary<Guid, DeletedRow>> AttributeAsync(
        string table, string timeColumn, IReadOnlyCollection<Guid> ids, DateTime? auditedSince, CancellationToken ct);
}
