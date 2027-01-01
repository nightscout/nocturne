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
    /// updated in place the live row holding the same (DataSource, SyncIdentifier), or left it as stored
    /// (<see cref="SyncUpsert{TRecord}.LeftAsStored"/>).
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
    /// Each of <paramref name="records"/> that a create would write onto a live row the history clamp hides from the
    /// reader, with the insulin of that row.
    /// </summary>
    /// <remarks>
    /// The reader may not see any value of such a row. The insulin only decides whether the write keeps the settings of
    /// the row (<see cref="Bolus.KeepsStoredInsulin"/>): neither the answer nor a refusal may depend on it.
    /// </remarks>
    /// <param name="records">The records about to be created.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IEnumerable<HiddenInsulin<T>>> FindHiddenInsulinsAsync(
        IReadOnlyCollection<T> records, CancellationToken ct = default);

    /// <summary>
    /// The records of <paramref name="records"/> whose (DataSource, SyncIdentifier) a live row the reader sees
    /// holds and that row is in a group (<see cref="Nocturne.Core.Models.V4.IV4Record.CorrelationId"/>), so a create
    /// updates the row in place and can leave its group to it.
    /// </summary>
    /// <param name="records">The records about to be created.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IEnumerable<T>> OfStoredGroupsAsync(IReadOnlyCollection<T> records, CancellationToken ct = default);

    /// <summary>
    /// The live rows of <paramref name="dataSource"/> with a time in [<paramref name="from"/>,
    /// <paramref name="to"/>], and among them those that other reads hide as copies of another source's record. It is
    /// for comparing what a source reports with what is stored of it, never for showing or adding up doses.
    /// </summary>
    Task<IReadOnlyList<T>> GetLiveFromSourceAsync(
        string dataSource, DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>
    /// The live rows of <paramref name="dataSource"/> stored under one of <paramref name="syncIdentifiers"/>, copies that
    /// other reads hide among them.
    /// </summary>
    Task<IReadOnlyList<T>> GetLiveBySyncIdentifierAsync(
        string dataSource, IReadOnlyCollection<string> syncIdentifiers, CancellationToken ct = default);

    /// <summary>
    /// Writes each of <paramref name="changes"/> onto the live row of <paramref name="dataSource"/> stored under one of
    /// its stored keys, and gives the row the sync key of the record. The row keeps its uuid and legacy id. A change
    /// that does not name exactly one row, whose row no longer holds the stored amount, or whose new key is held
    /// already, is left out and changes nothing.
    /// </summary>
    /// <returns>
    /// The changed rows, all of them <see cref="BulkWrite{TRecord}.Updated"/>. An exception thrown after the commit carries
    /// them (<see cref="CommittedWrite"/>).
    /// </returns>
    Task<BulkWrite<T>> ReplaceChangedAsync(
        string dataSource, IReadOnlyList<ChangedRecord<T>> changes, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Soft-deletes the live rows of <paramref name="dataSource"/> stored under one of <paramref name="keys"/>, for
    /// records their source deleted. A row that a person changed stays, as do carbs with food of another source or a person,
    /// and a copy another source reported becomes its
    /// group's primary.
    /// </summary>
    /// <param name="dataSource">The connector whose rows go.</param>
    /// <param name="keys">
    /// Their sync identifiers. A row with none is matched by its legacy id. One with a sync identifier is not: after
    /// <see cref="ReplaceChangedAsync"/> its legacy id is that of another record.
    /// </param>
    /// <param name="auditedSince">As for <see cref="ILegacyKeyedRepository{TRecord}.GetNewestCopiedAsync"/>.</param>
    /// <param name="origin">How the delete is announced.</param>
    /// <param name="ct">Stops the write.</param>
    /// <returns>The deleted rows.</returns>
    Task<IReadOnlyList<T>> WithdrawUneditedAsync(
        string dataSource, IReadOnlyCollection<string> keys, DateTime? auditedSince, WriteOrigin origin,
        CancellationToken ct = default);
}

/// <summary>A row the reader may not see that <paramref name="Sent"/> would be written onto.</summary>
/// <param name="Sent">The record about to be created.</param>
/// <param name="PatientInsulinId">The insulin the row was stored with, or null when it holds the settings of none.</param>
/// <typeparam name="TRecord">The V4 record type.</typeparam>
public sealed record HiddenInsulin<TRecord>(TRecord Sent, Guid? PatientInsulinId);

/// <summary>
/// A record its source now reports with other values, under a sync key those values are part of.
/// </summary>
/// <param name="StoredKeys">
/// The sync keys its row may be stored under. A row with no sync key is matched by its legacy id.
/// </param>
/// <param name="StoredAmount">The insulin or carbs of the row when it was read, so that a later edit is not written over.</param>
/// <param name="Record">The record as the source now reports it.</param>
/// <typeparam name="TRecord">The V4 record type.</typeparam>
public sealed record ChangedRecord<TRecord>(IReadOnlyList<string> StoredKeys, double StoredAmount, TRecord Record);

/// <summary>
/// The outcome of <see cref="ISyncKeyedRepository{T}.UpsertAsync"/>: the persisted record and whether
/// it was inserted rather than updated in place.
/// </summary>
/// <param name="Record">The persisted record, or the one sent where <paramref name="LeftAsStored"/>.</param>
/// <param name="Created">Whether the record was inserted.</param>
/// <param name="LeftAsStored">Whether nothing was written, since the writer's history clamp hides the stored record.</param>
/// <typeparam name="TRecord">The V4 record type.</typeparam>
public sealed record SyncUpsert<TRecord>(TRecord Record, bool Created, bool LeftAsStored = false);
