using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Entries;

/// <summary>
/// Decomposes legacy Entry records into v4 granular models (SensorGlucose, MeterGlucose, Calibration):
/// an upload creates or updates by legacy id, an edit writes onto the stored reading it was made to.
/// </summary>
internal interface IEntryDecomposer
{
    /// <summary>
    /// Writes a user's edit onto <paramref name="stored"/>, whatever id <paramref name="entry"/> carries. An edit
    /// of another type moves the reading, and one with <c>isValid: false</c> deletes it.
    /// </summary>
    /// <param name="entry">The edited legacy Entry.</param>
    /// <param name="stored">The reading to write onto, as <see cref="IEntryStore.GetForEditAsync"/> resolved it.</param>
    /// <param name="origin">Write classification of the written records.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>
    /// A <see cref="DecompositionResult"/> containing the created or updated v4 record.
    /// Returns an empty result if the entry type is unrecognized.
    /// </returns>
    Task<DecompositionResult> EditAsync(Entry entry, IV4Record stored, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Gives each of the uploaded <paramref name="entries"/> whose id is the ObjectId a stored text id is served as
    /// (<see cref="MongoObjectId.Coerce"/>) that stored id, looking only among the ids stored about its time.
    /// </summary>
    Task SettleServedIdsAsync(IEnumerable<Entry> entries, CancellationToken ct = default);

    /// <summary>
    /// Deletes all v4 records that were decomposed from a legacy Entry with the given ID.
    /// </summary>
    /// <param name="legacyId">The legacy Entry ID</param>
    /// <param name="origin">Write classification, as for <see cref="EditAsync"/>.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Total number of v4 records deleted across all tables</returns>
    Task<int> DeleteByLegacyIdAsync(string legacyId, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Deletes the stored entry <paramref name="stored"/>: every v4 record sharing its legacy id, or
    /// only <paramref name="stored"/> itself when it has none.
    /// </summary>
    /// <param name="stored">A stored <see cref="SensorGlucose"/>, <see cref="MeterGlucose"/> or
    /// <see cref="Calibration"/>.</param>
    /// <param name="origin">Write classification, as for <see cref="EditAsync"/>.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Total number of v4 records deleted; 0 when none was still stored.</returns>
    Task<int> DeleteStoredAsync(IV4Record stored, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>Delete at most one reading across all entry types, returning null on ambiguity.</summary>
    Task<long?> DeleteSingleAsync(string clientId, DateTime timestamp, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Bulk-deletes V4 records matching the given MongoDB-style find query.
    /// Parses time bounds from the find JSON and deletes across all glucose repositories.
    /// </summary>
    /// <param name="find">Optional MongoDB-style find query for time-range extraction.</param>
    /// <param name="origin">Write classification, as for <see cref="EditAsync"/>.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Total number of records deleted across all V4 tables.</returns>
    Task<long> BulkDeleteAsync(string? find, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Decomposes a batch of uploaded legacy entries into v4 records with a fixed number of queries
    /// whatever its size, except the read of the rows its served-shaped ids name, one statement per 50
    /// such ids per table. Each legacy id keeps the correlation id its stored rows carry, else is given
    /// a fresh one shared by its re-sends in the batch.
    /// </summary>
    /// <param name="entries">The legacy entries to decompose.</param>
    /// <param name="origin">Write classification, as for <see cref="EditAsync"/>.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>
    /// An <see cref="InvalidatingDecomposition{TRecord}"/> with the records created, updated and left unchanged, and
    /// the entries that deleted the reading they name, whose
    /// <see cref="DecompositionResult.CorrelationId"/> is the first entry's. Entries with unrecognised
    /// types are skipped.
    /// </returns>
    Task<InvalidatingDecomposition<Entry>> DecomposeBatchAsync(
        IReadOnlyList<Entry> entries, WriteOrigin origin, CancellationToken ct = default);

    /// <inheritdoc cref="IEntryService.ReadPulledCopiesAsync"/>
    Task<IReadOnlyDictionary<Entry, PulledCopy>> ReadPulledCopiesAsync(
        IReadOnlyList<Entry> entries, CancellationToken ct = default);

    /// <summary>
    /// Inserts the rows <paramref name="entries"/> decompose into when none of them is stored yet, mapped and
    /// attributed to devices as <see cref="DecomposeBatchAsync"/> does, each under a fresh correlation id, with one
    /// <see cref="WriteOrigin.Backfill"/> bulk create a table.
    /// </summary>
    /// <exception cref="ArgumentException">An entry is of a type Nocturne does not store. No row is inserted.</exception>
    Task ImportSeededAsync(IReadOnlyList<Entry> entries, CancellationToken ct = default);
}
