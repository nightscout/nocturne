using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// The (DataSource, SyncIdentifier) surface shared by the record types whose creates upsert on the
/// sync key.
/// </summary>
/// <typeparam name="T">The V4 record type stored by this repository.</typeparam>
public interface ISyncKeyedRepository<T> where T : class, IV4Record
{
    /// <summary>
    /// Whether a create on <paramref name="dataSource"/>/<paramref name="syncIdentifier"/> would be
    /// refused with <see cref="RecreationBlockedException"/> — the key is held by a row the user
    /// deleted and by no live row.
    /// </summary>
    /// <remarks>
    /// For callers that write two records under one key across separate contexts, so the refusal is
    /// known before the first write rather than after a committed half.
    /// </remarks>
    /// <param name="dataSource">The connector or uploader that minted the key.</param>
    /// <param name="syncIdentifier">The key's per-source identifier.</param>
    /// <param name="ct">Stops the read.</param>
    Task<bool> IsRecreationBlockedAsync(
        string dataSource, string syncIdentifier, CancellationToken ct = default);

    /// <summary>The live record <paramref name="dataSource"/> wrote under <paramref name="syncIdentifier"/>, or null.</summary>
    Task<T?> FindBySyncIdentifierAsync(string dataSource, string syncIdentifier, CancellationToken ct = default);

    /// <summary>
    /// <see cref="IV4Repository{T}.CreateAsync"/>, also reporting whether the write inserted a row or
    /// updated in place the live row holding the same (DataSource, SyncIdentifier).
    /// </summary>
    /// <exception cref="RecreationBlockedException">The key is held by a row the user deleted.</exception>
    Task<SyncUpsert<T>> UpsertAsync(T model, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// The stored timestamps of the live rows a create of <paramref name="records"/> would update in
    /// place, matched on (DataSource, SyncIdentifier). The create moves each such row to its
    /// record's timestamp.
    /// </summary>
    /// <param name="records">The records about to be created.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<DateTime>> GetUpsertTargetTimestampsAsync(
        IReadOnlyCollection<T> records, CancellationToken ct = default);

    /// <summary>
    /// Each of <paramref name="records"/> that a create would write onto a live row the reader sees, matched on
    /// (DataSource, SyncIdentifier), with that row.
    /// </summary>
    /// <param name="records">The records about to be created.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IEnumerable<(T Sent, T Stored)>> FindUpsertTargetsAsync(
        IReadOnlyCollection<T> records, CancellationToken ct = default);

    /// <summary>
    /// The records of <paramref name="records"/> whose (DataSource, SyncIdentifier) a live row the reader sees
    /// holds and that row is in a group (<see cref="Nocturne.Core.Models.V4.IV4Record.CorrelationId"/>), so a create
    /// updates the row in place and can leave its group to it.
    /// </summary>
    /// <param name="records">The records about to be created.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IEnumerable<T>> OfStoredGroupsAsync(IReadOnlyCollection<T> records, CancellationToken ct = default);
}

/// <summary>
/// The outcome of <see cref="ISyncKeyedRepository{T}.UpsertAsync"/>: the persisted record and whether
/// it was inserted rather than updated in place.
/// </summary>
/// <typeparam name="TRecord">The V4 record type.</typeparam>
public sealed record SyncUpsert<TRecord>(TRecord Record, bool Created);
