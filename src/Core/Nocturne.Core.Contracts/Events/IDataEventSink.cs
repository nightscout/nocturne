namespace Nocturne.Core.Contracts.Events;

/// <summary>
/// Generic driven port for data write-event propagation.
/// Adapters translate these into SignalR broadcasts, cache invalidation,
/// write-back to external systems, etc. Failures are non-fatal.
/// </summary>
/// <typeparam name="T">The domain model type whose lifecycle events are observed.</typeparam>
/// <remarks>
/// All methods have default no-op implementations so that sinks only need to
/// override the events they care about. The <see cref="CompositeDataEventSink{T}"/>
/// fans out calls to all registered sinks and swallows individual failures.
/// </remarks>
/// <seealso cref="CompositeDataEventSink{T}"/>
public interface IDataEventSink<in T>
{
    /// <summary>
    /// Called after one or more records of type <typeparamref name="T"/> have been created.
    /// </summary>
    /// <param name="items">The newly created records.</param>
    Task OnCreatedAsync(IReadOnlyList<T> items, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Called after a single record of type <typeparamref name="T"/> has been created.
    /// </summary>
    /// <param name="item">The newly created record.</param>
    Task OnCreatedAsync(T item, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Called after a record of type <typeparamref name="T"/> has been updated.
    /// </summary>
    Task OnUpdatedAsync(T item, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Called at most once per write, before the other calls for it, with what the write changed of the documents
    /// reads serve: those a client does not hold yet, those it holds under the same id, and those reads serve no
    /// more. They differ from the records created, updated and deleted when a record is served together with others
    /// or as one of several copies. Called only for <c>Treatment</c> sinks. A sink that keeps a client's documents
    /// equal to a read overrides it in place of <see cref="OnCreatedAsync(IReadOnlyList{T}, CancellationToken)"/>,
    /// <see cref="OnUpdatedAsync"/> and <see cref="OnDeletedAsync"/>.
    /// </summary>
    Task OnServedChangedAsync(
        IReadOnlyList<T> created, IReadOnlyList<T> updated, IReadOnlyList<T> removed, CancellationToken ct = default) =>
        Task.CompletedTask;

    /// <summary>
    /// Called after a record has been deleted.
    /// </summary>
    /// <param name="item">The deleted record, or <c>null</c> if it was not available.</param>
    Task OnDeletedAsync(T? item, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Raised by the V4 glucose repositories for every committed batch, whatever its
    /// <see cref="V4.WriteOrigin"/>, with each record the batch created, updated or deleted, and only for
    /// <c>Entry</c> sinks. Deletes that bypass the repository broadcast (delete by source, delete by time
    /// range) do not raise it. A sink that must see backfills and imports overrides it.
    /// </summary>
    Task OnWrittenAsync(IReadOnlyList<T> items, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Called after a bulk delete operation has completed.
    /// </summary>
    Task OnBulkDeletedAsync(long deletedCount, CancellationToken ct = default) => Task.CompletedTask;
}
