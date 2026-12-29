namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// Removes from an upstream the copies write-back sent of records a user or an API client deletes.
/// </summary>
/// <remarks>
/// The counterpart of <see cref="ITreatmentUpstreamDeletion"/> for records an upstream finds by one id. The
/// caller wraps each single delete in it and no other: a bulk delete stays local, and what a connector deletes goes
/// through <see cref="RemoveAsync"/>. A failure upstream, or in reading its configuration, is logged and never reaches the
/// caller; a failure of the delete itself does.
/// </remarks>
/// <typeparam name="T">The document the records go upstream as.</typeparam>
public interface IUpstreamDeletion<T>
{
    /// <summary>
    /// Runs <paramref name="delete"/> and, when it <paramref name="deleted"/> something, removes the upstream
    /// copies of the records <paramref name="ids"/> named that upstream had accepted a send of. What was sent
    /// is read after the delete, so that it names a first send accepted before the delete was committed.
    /// </summary>
    /// <param name="ids">The ids the records are deleted by: a legacy id or a row's uuid.</param>
    /// <param name="delete">The local delete, always run once.</param>
    /// <param name="deleted">Whether the delete removed anything.</param>
    /// <param name="ct">Cancels the operation up to the delete, and nothing after it.</param>
    /// <param name="committed">
    /// Told of every id a send of a deleted record can name it by, copies deleted with it included, once the delete is
    /// committed and before what was sent is read. A send accepted after that read has to find the delete by itself.
    /// </param>
    Task<TResult> DeletingAsync<TResult>(
        IReadOnlyCollection<string> ids, Func<Task<TResult>> delete, Func<TResult, bool> deleted, CancellationToken ct = default,
        Action<IReadOnlyCollection<string>>? committed = null);

    /// <summary>Removes the upstream copies of records that are deleted already, by the ids upstream accepted them under.</summary>
    Task RemoveAsync(IReadOnlyCollection<string> sentIds, CancellationToken ct = default);

    /// <summary>
    /// Removes the copy a send of <paramref name="sent"/> by this instance left upstream, when another write deleted the
    /// record meanwhile. Nothing is removed when upstream accepted no such send, or when the document may be one another
    /// writer stored, unless the delete itself removes that one too.
    /// </summary>
    /// <param name="sent">The document, as the same object the send was given.</param>
    /// <param name="deletedUpstream">
    /// Whether the delete ran in <see cref="DeletingAsync"/>. One that stays local, as a bulk delete does, leaves what
    /// another writer stored.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    Task RemoveAcceptedAsync(T sent, bool deletedUpstream, CancellationToken ct = default);
}

public static class UpstreamDeletionExtensions
{
    /// <summary>
    /// <see cref="IUpstreamDeletion{T}.DeletingAsync{TResult}"/>, or <paramref name="delete"/> alone where no
    /// write-back connector is installed.
    /// </summary>
    public static Task<TResult> AroundAsync<T, TResult>(
        this IUpstreamDeletion<T>? deletion, string id, Func<Task<TResult>> delete, Func<TResult, bool> deleted, CancellationToken ct) =>
        deletion is null ? delete() : deletion.DeletingAsync([id], delete, deleted, ct);

    /// <summary>The same for the delete of the row <paramref name="id"/>, which throws when it finds none.</summary>
    public static Task AroundAsync<T>(this IUpstreamDeletion<T>? deletion, Guid id, Func<Task> delete, CancellationToken ct) =>
        deletion.AroundAsync(
            id.ToString(),
            async () =>
            {
                await delete();
                return true;
            },
            deleted => deleted,
            ct);
}
