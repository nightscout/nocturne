using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Decomposes legacy Treatment records into v4 granular models (Bolus, CarbIntake, BGCheck, Note,
/// BolusCalculation, DeviceEvent, TempBasal, ProfileActivation) and writes the state spans of overrides,
/// temporary targets and pump suspensions through <see cref="IStateSpanService"/>.
/// Handles idempotent create-or-update based on LegacyId matching.
/// </summary>
/// <seealso cref="IStateSpanService"/>
internal interface ITreatmentDecomposer
{
    /// <summary>
    /// Decomposes a batch of legacy Treatments into v4 records with a fixed number of queries whatever
    /// the batch's size.
    /// </summary>
    /// <param name="treatments">The batch of legacy Treatments to decompose, in the order they were sent.</param>
    /// <param name="into">
    /// The decomposition to fill as each write commits, so a caller still reads what committed when the
    /// batch throws part-way.
    /// </param>
    /// <param name="origin">
    /// A <see cref="WriteOrigin.Live"/> write keeps the caller's attribution; a backfill's is
    /// system-attributed (<see cref="V4.DecomposerBase.SystemAttributedBatchWrites"/>).
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>What the batch wrote, and what each treatment of it wrote.</returns>
    Task<TreatmentDecomposition> DecomposeBatchAsync(
        IReadOnlyList<Treatment> treatments, WriteOrigin origin, CancellationToken ct = default,
        TreatmentDecomposition? into = null);

    /// <summary>
    /// Writes <paramref name="treatments"/> as edits of the treatments stored under their ids, as
    /// <see cref="DecomposeBatchAsync"/> writes them, except that no part of a stored treatment is claimed: each
    /// part keeps the sync key it holds, and a part an edit adds takes the key of the stored ones. The carbs half a
    /// first pre-bolus split adds has nothing stored under its own id, so it takes the key of the meal it was split
    /// from (<see cref="Treatment.PreBolusMealId"/>).
    /// </summary>
    Task<TreatmentDecomposition> EditBatchAsync(
        IReadOnlyList<Treatment> treatments, WriteOrigin origin, TreatmentDecomposition? into = null,
        CancellationToken ct = default);

    /// <summary>
    /// Gives each treatment that carries no <c>_id</c> the id it is stored under, or will be, as
    /// decomposition keys it: its <c>syncIdentifier</c>, else a synthetic id. Settled once, the id is kept.
    /// </summary>
    Task SettleIdentitiesAsync(IReadOnlyList<Treatment> treatments, CancellationToken ct = default);

    /// <summary>
    /// Gives each treatment that names itself by its <c>syncIdentifier</c> alone, and that nothing is stored under that
    /// name for, the id of the stored treatment <see cref="TreatmentFallbackKey"/> matches it to, and the client ids that
    /// one holds and it omits (<see cref="TreatmentClientId.KeepStored"/>).
    /// </summary>
    /// <param name="treatments">The treatments of a create.</param>
    /// <param name="clamped">Whether the writer's reads are limited to the last 24 hours.</param>
    /// <param name="ct">Cancels the lookup.</param>
    /// <returns>The treatments given an id, each with the client ids it was sent with (<see cref="TreatmentClientId.AllOf(Treatment)"/>).</returns>
    Task<IReadOnlyDictionary<Treatment, IReadOnlyList<string?>>> SettleSyncIdentifiersAsync(
        IReadOnlyList<Treatment> treatments, bool clamped, CancellationToken ct = default);

    /// <summary>
    /// Gives each of <paramref name="carbs"/>, split off a meal (<see cref="PreBolusSplit"/>), the id its
    /// carbs are stored under: that of the stored meal when the meal was sent under the id reads serve it by, and
    /// another of <see cref="PreBolusSplit.CarbsIdLookupForms"/> when they are held under that.
    /// </summary>
    Task SettleSplitCarbsIdsAsync(IReadOnlyList<Treatment> carbs, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetPumpSuspensionInputsAsync"/>
    Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.SettleDeletedPumpEventsAsync"/>
    Task SettleDeletedPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds);

    /// <inheritdoc cref="ITreatmentService.SettleWithdrawnPumpEventsAsync"/>
    Task SettleWithdrawnPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds, DateTime? auditedSince);

    /// <summary>
    /// Takes back what <paramref name="statuses"/>, pump snapshots already deleted or that say something else since, did to
    /// the pump suspensions, and gives that time to the records left (<see cref="V4.RemovedPumpEvents.SettleStatusAsync"/>).
    /// </summary>
    /// <remarks>As <see cref="SettleDeletedPumpEventsAsync"/>, it is not cancelled, and a failure is logged.</remarks>
    /// <param name="statuses">The snapshots, as they were.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    Task SettleGonePumpStatusesAsync(IReadOnlyCollection<PumpSnapshot> statuses, WriteOrigin origin);

    /// <inheritdoc cref="ITreatmentService.RemovePumpSuspensionsAsync"/>
    Task<int> RemovePumpSuspensionsAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.EditPumpEventsAsync"/>
    Task<T> EditPumpEventsAsync<T>(IReadOnlyCollection<(DeviceEvent Stored, DeviceEvent Sent)> edits, Func<Task<T>> write);

    /// <inheritdoc cref="ITreatmentService.FoldRestoredPumpEventsAsync"/>
    Task FoldRestoredPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds);

    /// <inheritdoc cref="ITreatmentService.ReplayPumpSuspensionsAsync"/>
    Task ReplayPumpSuspensionsAsync(
        IReadOnlyCollection<Guid> deviceEventIds, WriteOrigin origin,
        CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.FoldPumpSuspensionsAsync"/>
    Task FoldPumpSuspensionsAsync(IReadOnlyList<DeviceEvent> stored, WriteOrigin origin, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.MovePumpSuspensionsAsync"/>
    Task MovePumpSuspensionsAsync(IReadOnlyCollection<DeviceEvent> redated, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Deletes all v4 records that were decomposed from a legacy Treatment with the given ID, and
    /// every other source's copy deduplication linked them to: a user deleting a treatment deletes
    /// the event, not one source's report of it.
    /// </summary>
    /// <param name="legacyId">The legacy Treatment ID</param>
    /// <param name="origin">Write classification of the delete</param>
    /// <param name="ct">Cancels the operation</param>
    /// <returns>Total number of v4 records deleted across all tables</returns>
    Task<int> DeleteByLegacyIdAsync(string legacyId, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Deletes the Notes a treatment wrote beside each of <paramref name="spans"/>, which are served as
    /// part of the span and would otherwise be served as a Note treatment once it is deleted. Only
    /// Notes: another record under a span's legacy id belongs to a treatment that is not deleted.
    /// </summary>
    /// <returns>Total number of Notes deleted.</returns>
    Task<int> DeleteNotesServedWithSpansAsync(IReadOnlyCollection<StateSpan> spans, CancellationToken ct = default);

    /// <summary>
    /// Deletes the treatments stored under <paramref name="legacyIds"/> as their client's edit to
    /// <c>isValid: false</c> deletes them: as the system's delete, which a later upload of the id brings
    /// back, and leaving another source's copy of the same dose live.
    /// </summary>
    /// <returns>Total number of v4 records deleted across all tables.</returns>
    Task<int> InvalidateAsync(IReadOnlyCollection<string> legacyIds, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// <see cref="InvalidateAsync"/> as the scope's writer: a person's delete in their app, which a later upload of the id
    /// does not undo. It takes <paramref name="sameDose"/> in the same transaction, by row alone: what else is stored under
    /// their legacy ids, such as the bolus carbs were sent with, is another dose.
    /// </summary>
    Task<int> TakeBackAsync(
        string legacyId, IReadOnlyCollection<StoredTreatmentRow> sameDose, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// The subset of <paramref name="legacyIds"/> held only by records the user deleted, which a
    /// re-upload under that id does not bring back.
    /// </summary>
    Task<IReadOnlySet<string>> GetDeletedByUserAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.DeleteFromSourceAsync"/>
    Task<int> DeleteFromSourceAsync(string source, IReadOnlySet<string> legacyIds, CancellationToken ct = default);

    /// <summary>The rows <see cref="BulkDeleteAsync"/> would delete; none for a find it refuses.</summary>
    Task<IReadOnlyList<StoredTreatmentRow>> GetRowsInWindowAsync(string? find, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetStoredIdsFromSourceAsync"/>
    Task<IReadOnlyDictionary<string, DateTime>> GetLegacyIdsFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetKeptDosesAsync"/>
    Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(
        string source, IReadOnlyCollection<Treatment> treatments, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetOpenSpansFromSourceAsync"/>
    Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpansFromSourceAsync(
        string source, StoredTreatmentKey? after, int limit, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetClosedSpansFromSourceAsync"/>
    Task<IReadOnlyList<StoredTreatmentKey>> GetClosedSpansFromSourceAsync(
        string source, DateTime from, DateTime before, StoredTreatmentKey? after, int limit, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.RekeyClientIdRecordsAsync"/>
    Task<int> RekeyClientIdRecordsAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.ResolveStoredIdentitiesAsync"/>
    Task<IReadOnlySet<Treatment>> ResolveStoredIdentitiesAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.SelectForRepublishAsync"/>
    Task<TreatmentRepublish> SelectForRepublishAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken ct = default);

    /// <summary>
    /// The write of <see cref="ITreatmentService.RepublishSpansAsync"/>, which announces what it returns.
    /// </summary>
    /// <returns>The treatments whose spans were written.</returns>
    Task<IReadOnlyList<Treatment>> RepublishSpansAsync(
        string source, IReadOnlyList<Treatment> treatments, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Bulk-deletes V4 treatment records matching the optional find filter (time range).
    /// </summary>
    /// <param name="find">Optional Nightscout-compatible find query for time range filtering.</param>
    /// <param name="origin">Write classification of the delete.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Total number of V4 records deleted across all treatment tables.</returns>
    Task<long> BulkDeleteAsync(string? find, WriteOrigin origin, CancellationToken ct = default);
}
