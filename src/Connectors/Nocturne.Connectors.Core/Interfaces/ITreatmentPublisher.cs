using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.Connectors.Core.Interfaces;

public interface ITreatmentPublisher
{
    /// <remarks>
    /// Rows <paramref name="source"/> stored under a treatment's client id (<see cref="TreatmentClientId"/>)
    /// are moved onto the treatment's own id before the write, unless that id is already stored.
    /// </remarks>
    Task<bool> PublishTreatmentsAsync(
        IEnumerable<Treatment> treatments,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    Task<bool> PublishBolusesAsync(
        IEnumerable<Bolus> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    Task<bool> PublishCarbIntakesAsync(
        IEnumerable<CarbIntake> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes the carbs of meals that a source gives twice, by the rule of <see cref="MealCarbs"/> over what is stored.
    /// </summary>
    /// <param name="records">The carbs of the boluses and of the entries that may be written.</param>
    /// <param name="entries">Every entry of these meals.</param>
    /// <param name="source">The source whose rows are compared.</param>
    /// <param name="origin">How the write is announced.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the store took the write.</returns>
    Task<bool> PublishMealCarbsAsync(
        IEnumerable<CarbIntake> records,
        IReadOnlyList<MealEntry> entries,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    Task<bool> PublishBGChecksAsync(
        IEnumerable<BGCheck> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    Task<bool> PublishBolusCalculationsAsync(
        IEnumerable<BolusCalculation> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the spans and reconciles the source's window of them, from the first start to the last:
    /// a stored span of the source in that window that neither the batch nor <paramref name="kept"/>
    /// carries is soft-deleted, unless <paramref name="reconcile"/> is false.
    /// </summary>
    /// <param name="records">The spans.</param>
    /// <param name="source">The source whose window is reconciled.</param>
    /// <param name="origin">How the write is announced.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="kept">
    /// The legacy ids the source still has that this batch does not carry: those of the other batches of one read,
    /// for a source that publishes it a stretch of time at a time, and those of records the connector left out.
    /// </param>
    /// <param name="reconcile">
    /// Whether to soft-delete. True only for a batch that, with <paramref name="kept"/>, is a complete read of
    /// its range: a span missing from a partial one may still be at the source. A re-correction passes false:
    /// it moves and inserts spans and deletes none, since a stored span it did not fetch still holds its old
    /// time and lies in the window of the new ones.
    /// </param>
    /// <param name="positionOf">
    /// Reads the source's own position from a legacy id, for a source whose stored times a time zone history
    /// edit can move. A stored span whose position lies outside the range of the batch's own
    /// (<see cref="SourceReadRange"/>) is then kept, whatever its stored time. Every position inside that range
    /// counts as read, so the batch must be a complete read of it.
    /// </param>
    /// <param name="scheduleAsRead">
    /// Whether the <see cref="TempBasal.ScheduledRate"/> of the records is the one in force when the batch was read,
    /// not when each span ran. The newest span then keeps its rate, however long before the read it ended, so it is
    /// wrong if the schedule changed in between. An older one that is not stored yet keeps it only
    /// by the rule of <see cref="CompleteTempBasalsAsync"/>, and is otherwise stored with an unknown rate. The batch
    /// must be the whole read, since the rule is judged by the rows stored for it.
    /// </param>
    Task<bool> PublishTempBasalsAsync(
        IEnumerable<TempBasal> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default,
        IReadOnlySet<string>? kept = null,
        bool reconcile = true,
        Func<string, SourcePosition?>? positionOf = null,
        bool scheduleAsRead = false);

    /// <summary>
    /// Gives each live temp basal of <paramref name="source"/> what it was stored without and the record of its
    /// legacy id now has, which a publish skips: its rate, or the end of a
    /// <see cref="TempBasalOrigin.Suspended"/> one. Nothing known is replaced, a rate of 0 included.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rate is for a source that reports it only as a difference from the schedule in force when it is read, so
    /// a record carries that schedule, not the one its span ran under. A rate is therefore filled only when, of the
    /// rows stored for <paramref name="records"/>, the last one before it with a known
    /// <see cref="TempBasal.ScheduledRate"/> has the same one, and so has the first one after it, if any: the
    /// schedule then reads the same on both sides of the gap. Without a row before it, or when any two differ, the
    /// rate stays unknown. A schedule that changed and changed back inside the gap is not seen.
    /// </para>
    /// <para>
    /// An end is written as the source sent it, and not at all when it is before the start.
    /// <paramref name="resumedAt"/> names no suspension, so it ends one only when the newest temp basal the source has
    /// stored is an open suspension that started before it and that <paramref name="records"/> do not carry, and no
    /// delivery in <paramref name="records"/> lies between the two. A rate of 0 worked out from a schedule that is not
    /// known, by the rule above, can hide a delivery and counts as one. A suspension that started more than
    /// <see cref="TempBasal.MaxDuration"/> before it stays open. A closed suspension withholds basal up to its end,
    /// where readers can stop an open one sooner, so an end taken from another suspension's Resume would withhold
    /// too much.
    /// </para>
    /// </remarks>
    /// <param name="records">The spans, as the source now reads them.</param>
    /// <param name="source">The source whose rows are completed.</param>
    /// <param name="origin">How the write is announced.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="resumedAt">When the pump resumed from a suspension whose start the source no longer sends.</param>
    /// <returns>Whether the store took the write.</returns>
    Task<bool> CompleteTempBasalsAsync(
        IEnumerable<TempBasal> records,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default,
        DateTime? resumedAt = null);

    /// <summary>
    /// Gives each live temp basal of <paramref name="source"/> the rate and the length that the record of its legacy id
    /// now has, where they differ: for a source whose ids hold neither, since a publish skips a stored id. The row keeps
    /// its start and its uuid, and its origin is settled again for a new rate.
    /// </summary>
    /// <remarks>
    /// An unknown rate or length replaces no known one. Of several records with one id, the ones with a length count,
    /// and a row that one of them agrees with stays as it is, so their order changes nothing. A rate or length that a
    /// person set stays (<see cref="IPersonEditable"/>).
    /// </remarks>
    /// <param name="records">The spans, as the source now reads them.</param>
    /// <param name="source">The source whose rows are corrected.</param>
    /// <param name="origin">How the write is announced.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>How many rows were corrected. A failure of the store is thrown.</returns>
    Task<int> CorrectTempBasalsAsync(
        IEnumerable<TempBasal> records,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves each live temp basal of <paramref name="source"/> that a record names by legacy id to the
    /// record's start, end and offset, where they differ. It only updates rows: for a source whose stored
    /// times it now reads otherwise, which a publish never overwrites.
    /// </summary>
    /// <param name="records">The spans, as the source now reads them.</param>
    /// <param name="source">The source whose rows move.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="keepLengthOf">
    /// The legacy ids of the spans that keep their stored length, so their end moves with their start, because
    /// what ends them is not in the events read.
    /// </param>
    /// <param name="movesFrom">
    /// The start a row must still have to move, by legacy id, for a source that moves its rows at every read. Such a
    /// row keeps its stored length, whatever <paramref name="keepLengthOf"/> says, and what a person made of it.
    /// Null moves every row.
    /// </param>
    /// <returns>Whether the store took the moves.</returns>
    Task<bool> RedateTempBasalsAsync(
        IEnumerable<TempBasal> records,
        string source,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? keepLengthOf = null,
        IReadOnlyDictionary<string, DateTime>? movesFrom = null);

    /// <summary>As <see cref="RedateTempBasalsAsync"/>, for bolus calculations and their time.</summary>
    /// <returns>Whether the store took the moves.</returns>
    Task<bool> RedateBolusCalculationsAsync(
        IEnumerable<BolusCalculation> records,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>As <see cref="RedateTempBasalsAsync"/>, for boluses and their time.</summary>
    /// <returns>Whether the store took the moves.</returns>
    Task<bool> RedateBolusesAsync(
        IEnumerable<Bolus> records,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>As <see cref="RedateTempBasalsAsync"/>, for carb intakes and their time.</summary>
    /// <returns>Whether the store took the moves.</returns>
    Task<bool> RedateCarbIntakesAsync(
        IEnumerable<CarbIntake> records,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>As <see cref="RedateTempBasalsAsync"/>, for basal injections and their time.</summary>
    /// <returns>Whether the store took the moves.</returns>
    Task<bool> RedateBasalInjectionsAsync(
        IEnumerable<BasalInjection> records,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>As <see cref="RedateTempBasalsAsync"/>, for blood glucose checks and their time.</summary>
    /// <returns>Whether the store took the moves.</returns>
    Task<bool> RedateBGChecksAsync(
        IEnumerable<BGCheck> records,
        string source,
        CancellationToken cancellationToken = default);

    Task<bool> PublishBasalInjectionsAsync(
        IEnumerable<BasalInjection> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISyncKeyedRepository{T}.GetLiveFromSourceAsync"/>
    Task<IReadOnlyList<Bolus>> GetStoredBolusesAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISyncKeyedRepository{T}.GetLiveFromSourceAsync"/>
    Task<IReadOnlyList<CarbIntake>> GetStoredCarbIntakesAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ISyncKeyedRepository{T}.GetLiveFromSourceAsync"/>
    Task<IReadOnlyList<BasalInjection>> GetStoredBasalInjectionsAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes boluses whose amount the source changed onto their stored rows, where a publish would insert a second
    /// bolus (<see cref="ISyncKeyedRepository{T}.ReplaceChangedAsync"/>). A row whose treatment Nightscout holds from
    /// write-back is sent there again.
    /// </summary>
    /// <returns>How many rows changed. A failure of the store is thrown.</returns>
    Task<int> ReplaceChangedBolusesAsync(
        IReadOnlyList<ChangedRecord<Bolus>> changes,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>As <see cref="ReplaceChangedBolusesAsync"/>, for the carbs of those boluses.</summary>
    /// <returns>How many rows changed. A failure of the store is thrown.</returns>
    Task<int> ReplaceChangedCarbIntakesAsync(
        IReadOnlyList<ChangedRecord<CarbIntake>> changes,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>As <see cref="ReplaceChangedBolusesAsync"/>, for basal injections.</summary>
    /// <returns>How many rows changed. A failure of the store is thrown.</returns>
    Task<int> ReplaceChangedBasalInjectionsAsync(
        IReadOnlyList<ChangedRecord<BasalInjection>> changes,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes each of <paramref name="rows"/>, boluses read of <paramref name="source"/>, that still holds the
    /// amount it was read with, as a system sweep: the source can publish it again. The document that Nightscout holds
    /// from write-back goes with it.
    /// </summary>
    /// <returns>How many rows were deleted. A failure of the store is thrown.</returns>
    Task<int> DeleteUnchangedBolusesAsync(
        IReadOnlyList<Bolus> rows,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes the records of <paramref name="type"/> that <paramref name="source"/> deleted
    /// (<see cref="ISyncKeyedRepository{T}.WithdrawUneditedAsync"/>), as a system sweep, so a person's change stays and
    /// the source can publish them again. The documents that Nightscout holds from write-back go with them, and so does what
    /// a pump suspend or resume did to the pump suspensions, but for a suspension a person changed.
    /// </summary>
    /// <param name="type">Boluses, carb intakes, basal injections, BG checks, notes or device events.</param>
    /// <param name="source">The connector data source the records were written under.</param>
    /// <param name="keys">The keys of the records.</param>
    /// <param name="cancellationToken">Stops the write.</param>
    /// <returns>How many rows were deleted. A failure of the store is thrown.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="type"/> is none of these.</exception>
    Task<int> WithdrawTreatmentsAsync(
        SyncDataType type,
        string source,
        IReadOnlySet<string> keys,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="DeleteUnchangedBolusesAsync"/>, for carb intakes and their carbs. One with a food line stays: a
    /// person put the food there.
    /// </summary>
    /// <returns>How many rows were deleted. A failure of the store is thrown.</returns>
    Task<int> DeleteUnchangedCarbIntakesAsync(
        IReadOnlyList<CarbIntake> rows,
        string source,
        CancellationToken cancellationToken = default);

    /// <param name="source">The connector data source the records were written under.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<DateTime?> GetLatestTreatmentTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The newest record <paramref name="source"/> has stored of the one treatment type
    /// <paramref name="type"/> lands as, or <c>null</c> when it has stored none. Unlike
    /// <see cref="GetLatestTreatmentTimestampAsync(string, DateTime, CancellationToken)"/>, which answers
    /// for every treatment type at once, a sibling type's newer record cannot stand in for it.
    /// </summary>
    /// <param name="type">The sync data type, which lands as one treatment type.</param>
    /// <param name="source">The connector data source the records were written under.</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="type"/> is not a treatment type.</exception>
    Task<DateTime?> GetLatestTreatmentTimestampAsync(
        SyncDataType type,
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// An estimate of the newest time <paramref name="source"/> gave, for a source with no record left whose time no
    /// person changed, or null when none of its records was moved. The source's own time is not stored, so the
    /// estimate can be after it.
    /// </summary>
    /// <param name="type">The sync data type to read, or null for every treatment type together.</param>
    /// <param name="source">The connector data source the records were written under.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<DateTime?> GetMovedTreatmentPointAsync(
        SyncDataType? type,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The legacy ids of the treatment records <paramref name="source"/> has stored with an event
    /// time in [<paramref name="from"/>, <paramref name="to"/>], each with that event time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredTreatmentIdsAsync(
        string source,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ITreatmentService.GetKeptDosesAsync"/>
    Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(
        string source,
        IReadOnlyCollection<Treatment> treatments,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ITreatmentService.GetOpenSpansFromSourceAsync"/>
    Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpanTreatmentsAsync(
        string source,
        StoredTreatmentKey? after,
        int limit,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="ITreatmentService.GetClosedSpansFromSourceAsync"/>
    Task<IReadOnlyList<StoredTreatmentKey>> GetClosedSpanTreatmentsAsync(
        string source,
        DateTime from,
        DateTime before,
        StoredTreatmentKey? after,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live carb intakes held under one of <paramref name="legacyIds"/>, by legacy id.
    /// </summary>
    Task<IReadOnlyDictionary<string, CarbIntake>> GetStoredCarbIntakesAsync(
        IReadOnlyCollection<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.V4.Repositories.ICarbIntakeRepository.GetDeletedByPersonAsync"/>
    Task<IReadOnlyList<DeletedCarbs>> GetDeletedCarbIntakesAsync(
        string source,
        DateTime from,
        DateTime to,
        TimeSpan sameMeal,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the foods of deleted carb intakes of <paramref name="source"/> to the ones it stored again
    /// (<see cref="Nocturne.Core.Contracts.V4.Repositories.ICarbIntakeRepository.FindFoodHandOversAsync"/>). When
    /// <paramref name="complete"/>, no more of them come, so the food entries that are left wait for a match again. Call it
    /// before new food entries are linked to the intakes: one with a food gets no other.
    /// </summary>
    /// <returns>How many intakes got foods. A failure of the store is thrown.</returns>
    Task<int> ReturnFoodsAsync(string source, bool complete, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="IFingerprintedLegacyKeys.GetHeldLegacyIdsAsync"/>
    Task<HeldLegacyIds> GetHeldCarbIntakeIdsAsync(
        IReadOnlyCollection<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live boluses <paramref name="source"/> has stored under one of <paramref name="legacyIds"/>, by legacy id.
    /// </summary>
    Task<IReadOnlyDictionary<string, Bolus>> GetStoredBolusesAsync(
        string source,
        IReadOnlyCollection<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live basal injections <paramref name="source"/> has stored under one of <paramref name="legacyIds"/>, by legacy id.
    /// </summary>
    Task<IReadOnlyDictionary<string, BasalInjection>> GetStoredBasalInjectionsAsync(
        string source,
        IReadOnlyCollection<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes treatments a source may already have delivered: one never stored is created, and
    /// one the source has changed since it was stored is written again. Nothing the user deleted
    /// comes back.
    /// </summary>
    /// <remarks>
    /// A changed override or temporary target is written onto its state span in place, which settles
    /// the spans around it. One whose span was stored with no fingerprint of the source is taken as
    /// it stands. A stored profile switch is never written again.
    /// </remarks>
    /// <returns>How many were written, or null when the write failed.</returns>
    Task<int?> PublishRecentTreatmentsAsync(
        IEnumerable<Treatment> treatments,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes <paramref name="source"/>'s treatment records under <paramref name="legacyIds"/>
    /// as a system sweep, so the source can publish them again should they reappear.
    /// </summary>
    Task<int> DeleteTreatmentsAsync(
        string source,
        IReadOnlySet<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <summary>As <see cref="DeleteTreatmentsAsync"/>, for the temp basals alone.</summary>
    Task<int> DeleteTempBasalsAsync(
        string source,
        IReadOnlySet<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="DeleteTreatmentsAsync"/>, for the boluses and their calculations alone: carbs under the same ids stay.
    /// </summary>
    Task<int> DeleteBolusesAsync(
        string source,
        IReadOnlySet<string> legacyIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies every patient insulin of an instance this tenant mirrors
    /// (<see cref="Nocturne.Core.Contracts.V4.Repositories.IPatientInsulinRepository.MirrorAsync"/>). A publish of
    /// boluses or basal injections adds the insulins it names, so this comes before them.
    /// </summary>
    /// <param name="insulins">The insulins, each with the id it has on that instance.</param>
    /// <param name="copiedBefore">The ids an earlier publish copied.</param>
    /// <param name="source">The connector data source.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>What the tenant holds now, or null when the store failed.</returns>
    Task<MirroredRows?> MirrorPatientInsulinsAsync(
        IReadOnlyList<PatientInsulin> insulins,
        IReadOnlyCollection<Guid> copiedBefore,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>Whether the tenant has any patient insulin.</summary>
    Task<bool> HasPatientInsulinsAsync(CancellationToken cancellationToken = default);
}
