using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>HistoryClampLiftExtensions.WriteWithHistoryClampLiftedAsync</c> runs a statement as an
/// unclamped reader would, so it is limited to the members listed here; its remarks say what a lifted
/// write may reach. A new caller is added here deliberately or not at all.
/// </summary>
/// <remarks>
/// The <c>NocturneDbContext.SaveStampedAsync</c> entry is not one write but all of them: every save
/// by a clamped reader that only inserts runs lifted, wherever it is made. That is safe while an
/// insert can return nothing but the row it wrote, which <see cref="HistoryClampLiftPremiseTests"/>
/// holds: no <c>ON CONFLICT</c> (which would update and return an existing row), no trigger, and no
/// column default but a literal or the clock.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class HistoryClampLiftAllowlistTests
{
    private const string Method = nameof(HistoryClampLiftExtensions.WriteWithHistoryClampLiftedAsync);

    private static readonly string[] Allowed =
    [
        "src/Infrastructure/Nocturne.Infrastructure.Data/NocturneDbContext.cs: NocturneDbContext.SaveStampedAsync",
        // The end of a site worn for days depends on events and sites the clamp hides, and an event that a clamped
        // writer adds ends it. They decide what is written to site_placements and are never answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/SitePlacementSettlement.cs: SitePlacementSettlement.AnyAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/SitePlacementSettlement.cs: SitePlacementSettlement.SettleAsync",
        // The recent carbs that have a food say only which treatments clients are told of after a write of a food. Only ids leave it.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TreatmentFoodRepository.cs: TreatmentFoodRepository.GetCarbIntakesWithFoodAsync",
        // A user's delete reaches every copy of the record's duplicate group, hidden copies included, by statement.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/AuditedBulkDeleteExtensions.cs: AuditedBulkDeleteExtensions.SoftDeleteRowsAsync",
        // Sets each row's duplicate flag from its links, which reach rows the clamp hides, and returns only a count.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.DeriveFlagsAsync",
        // The copies the clamp hides, of a record the caller named, are read and written by id: tracked here and saved by SaveHiddenAsync.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.HiddenRowsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.SaveHiddenAsync",
        // The repick's reads (this and LiveSpanEndsAsync) feed only its choice of primary and never reach the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.LiveIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.LiveSpanEndsAsync",
        // When a group's members arrived and which are live only decide whether its primary is stamped and sent
        // again; no row read reaches the caller, which reads the primaries back through its own clamp.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.ReidentifiedAsync",
        // Which rows a relink took out of the group clients hold is decided over all of it. Only row ids leave it, and the
        // records are read under the writer's own clamp.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.ServedGroupsAsync",
        // The stamp of a promoted copy reaches the copy whether or not the clamp shows it, and returns only a count.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.TouchAsync",
        // The hidden mark of the inferred sensor starts is the tenant's, set by its settings write: a clamped writer
        // marks the starts its clamp hides from it too. It returns only a count.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/InferredSensorSessionVisibility.cs: InferredSensorSessionVisibility.SetInferredSensorSessionsHiddenAsync",
        // The stream flag reads the whole of each bucket it decides, and returns only a count.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/GlucoseStreamFlags.cs: GlucoseStreamFlags.AfterRowsChangedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/GlucoseStreamFlags.cs: GlucoseStreamFlags.RecomputeAsync",
        // The mark of a loop's own records in a deleted source reaches each copy of them, hidden or not, and neither returns a row.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/LoopRecords.cs: LoopRecords.MarkAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/LoopRecords.cs: LoopRecords.Marks.WithholdLinkedAsync",
        // The restore's check of the unique keys a restored row would take: the index enforces them over the whole tenant, so the check reads hidden rows too.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/SoftDeleteRestoreExtensions.cs: SoftDeleteRestoreExtensions.FindLiveKeyClashesAsync",
        // The copies of a reopened span's group the clamp hides only decide whether the reopen is held; they are
        // read untracked and never written or answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/StateSpanSupersessionExtensions.cs: StateSpanSupersessionExtensions.HiddenMembersAsync",
        // The supersession a removed or arrived span leaves (this and SupersedeByArrivedAsync) sets the end and pointer of the spans it ends from a lifted read of their successors. It answers them only to a restore, an upload, a fold and an edit, which take them onto the rows they give back.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/StateSpanSupersessionExtensions.cs: StateSpanSupersessionExtensions.ReopenSupersededAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/StateSpanSupersessionExtensions.cs: StateSpanSupersessionExtensions.SupersedeByArrivedAsync",
        // A retried clear of a do-not-disturb window the caller names by id, cleared before the clamp's window, answers with that window as the first clear did. It is the one lifted read that returns a row the clamp hides.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/DndWindowRepository.cs: DndWindowRepository.ClearedBeforeTheClampAsync",
        // A new window ends the overlapping windows read under the clamp, and may end one before the clamp's
        // window, which leaves that row outside what the clamp shows.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/DndWindowRepository.cs: DndWindowRepository.CreateAsync",
        // Deleting an account erases the notices that name it, which the clamp hides once old or archived. The
        // erased notices go back only to be broadcast to the person who held each.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SubjectRepository.cs: SubjectRepository.ScrubTenantRowsAsync",
        // A run completed at a time before the clamp's window: it targets only running instances, which the clamp
        // shows, and reads back only the one it completed.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.CompleteInstanceAsync",
        // A report is compared with the period of the configuration history it falls in, hidden or not, and changes it.
        // No row is answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/AidConfigurationRepository.cs: AidConfigurationRepository.RecordAsync",
        // The run a taken-back run had replaced can have ended before the clamp's window. The read only decides whether
        // a start is refused and what it completes; the revert gives back only runs that are running again.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.GetCompletedByAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.RevertStartAsync",
        // What the copies of one device change did to a tracker, or whether it moved on since, decides what a write does
        // to it, whoever writes. The runs found are taken back, reopened, or given the end of the record that stands.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.GetStartedByAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.FindRunAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.HasDeviceEventAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.HasRunEndedAfterAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.GetDefinitionsCompletedByAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.GetCompletersAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.MoveEndAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.ReopenCompletedByAsync",
        // Deleting a tenant deletes every row it has, whoever asks, and answers no row.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/TenantDrain.cs: TenantDrain.OverDeadRowsAsync",
        // The records that came to stand for a change go to the trackers only, for the same decision.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/TrackerRepicks.cs: TrackerRepicks.TellAsync",
        // The stamp of what write-back is sending and sent reaches rows the clamp hides, and returns only a count.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/WriteBackSentStamp.cs: WriteBackSentStamp.RunAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/WriteBackSentStamp.cs: WriteBackSentStamp.RemovingAsync",
        // Which documents a delete removes upstream, and which one an edit goes onto, is decided by rows the clamp hides too.
        // Only ids come back: they go upstream, or tell the sends under way of a delete, and never to the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetDeletedDocumentsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetHeldCopyKeyAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetCarbsOfMealAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetLegacyIdAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetRowsWithASentCopyAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetLiveRowsUnderAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetEverStoredAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetCopiesOfTakenBackAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetCopiesBehindConnectorsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetRowsOnlyTheirDocumentHoldsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetRowsInTheirDocumentAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.IsWrittenOntoAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetStayedDocumentsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetSentRowsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/WriteBackSentStamp.cs: WriteBackSendAcceptedQuery.RowsOfDeleteAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/WriteBackSentStamp.cs: WriteBackSendAcceptedQuery.SentDocumentsOfDeletedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/WriteBackSentStamp.cs: WriteBackSendAcceptedQuery.DocumentsOfOvertakenAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/WriteBackSentIds.cs: WriteBackSentIds.StampAsync",
        // The pump fold judges each status against the ones around it and the spans already folded, hidden or not,
        // so a clamped upload folds as an unclamped one does, but changes no hidden span. They decide what it writes and are never answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetTimelineAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetFirstDeliveringAfterAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetSuspendedRunAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetFirstSuspendedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.IsPumpSuspensionCorrectedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.UserDeletedKeysAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetNearestReportingAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetFirstOfSilenceAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetPageAfterAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetReportsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/PumpSnapshotRepository.cs: PumpSnapshotRepository.GetByIdsPastClampAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.GetStateSpansKeyedOrEndingPastClampAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.GetStateSpansAroundPastClampAsync",
        // The override fold opens no span for an override a person deleted, whoever uploads the status that repeats it.
        // Both reads only decide that and are never answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.GetDeletedOverridesAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/ApsSnapshotRepository.cs: ApsSnapshotRepository.GetSentOverridesAsync",
        // The same fold reads the pump suspends and resumes around an uploaded one.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceEventRepository.cs: DeviceEventRepository.GetKeyedTimelineAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceEventRepository.cs: DeviceEventRepository.GetFirstKeyedAfterAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceEventRepository.cs: DeviceEventRepository.GetByLegacyIdsPastClampAsync",
        // A keyed upsert finds the row its key holds even when the clamp hides it, since the unique index spans
        // the tenant, and overwrites it with the writer's record. The answer carries only what the writer sent, and
        // a V4 row the clamp hides keeps its correlation id (KeptCorrelationIds).
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/ActivityRecordRepository.cs: ActivityRecordRepository.WriteOnceAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/Health/HealthSeriesUpsertPlan.cs: HealthSeriesUpsertPlan.StoredKeys.ReadAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/Health/HealthSeriesUpsertPlan.cs: HealthSeriesUpsertPlan.StoredKeys.ReadRowsBesideRevivedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/Health/HealthSeriesRepository.cs: HealthSeriesRepository.UpsertOnceAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SleepSessionRepository.cs: SleepSessionRepository.SaveAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SleepSessionRepository.cs: SleepSessionRepository.KeepEditsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SleepSessionRepository.cs: SleepSessionRepository.UpsertSessionAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.LoadHiddenGoverningSpansAsync",
        // The one save of the spans a write takes, found under the clamp or by a key the writer sent. The write may
        // end one the clamp shows before the clamp's window.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/StateSpanSettlement.cs: StateSpanSettlement.SaveLiftedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.SupersedersOfAsync",
        // A fold hands back the spans it read past the clamp. One the clamp hides may end earlier, never inside the
        // window, and is not answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.UpdateBatchAsync",
        // The category a span and its copies are stored in when they are written, hidden copies included, only decides
        // whether the write goes on.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.LockToWriteAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.LockUploadedOverAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentTables.cs: DecomposedTreatmentTables.LockSpansAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SystemEventRepository.cs: SystemEventRepository.HiddenRowsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SystemEventRepository.cs: SystemEventRepository.SaveBatchAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.SplitBySyncKeyAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.UpsertStoredAsync",
        // A write by id or key of a record the clamp shows may move it before the window.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/Health/HealthSeriesRepository.cs: HealthSeriesRepository.UpdateOnceAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/ProfileActivationRepository.cs: ProfileActivationRepository.SaveChangedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.BulkUpsertByLegacyIdAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.SaveUpdateAsync",
        // Which records an upsert would refuse, asked before a write of more than one table. The upsert's own refusal says the same.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.FindRefusedMovesAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.SplitLegacyIdUpdatesAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.UpsertSplit.SaveAsync",
        // The records a person added to the group of a re-sent record follow it to the id its source names, hidden
        // ones too, since half a meal left behind is another meal. No row is answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/TreatmentGroups.cs: TreatmentGroups.MoveAsync",
        // Whether a key's activation belongs to another kind of writer only decides whether the upload is refused.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/ProfileActivationRepository.cs: ProfileActivationRepository.IsHeldByAnotherWriterAsync",
        // The unique legacy-id index spans the tenant, so an insert checks the ids hidden rows hold; the
        // check only decides whether to insert, and returns no row.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.BlockingLegacyIdsAsync",
        // The unique sync-key index spans the tenant, so a legacy-id upsert that claims a row checks the
        // keys hidden rows hold; the check only decides which key the row keeps, and returns no row.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.KeepSyncKeysHeldElsewhereAsync",
        // A status's extras row and sensor state report are held off a re-send by the correlation id their
        // group's stored rows hold, hidden or not; the check only decides whether to insert, and returns no row.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceStatusExtrasRepository.cs: DeviceStatusExtrasRepository.BlockingCorrelationIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SensorStateReportRepository.cs: SensorStateReportRepository.SplitUpsertsAsync",
        // The meal endpoint's recreation check agrees with the lifted sync-key match it guards; it returns a
        // bool the write's own refusal already gives.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.IsRecreationBlockedAsync",
        // The insulin of a hidden dose sent again decides only whether the write keeps the insulin settings of the row; no answer or refusal depends on it.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.FindHiddenInsulinsAsync",
        // A save of sleep asks which deleted night its id names, as the upsert after it matches; it returns only a bool.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/ActivityRecordRepository.cs: ActivityRecordRepository.IsSleepDeletedByUserAsync",
        // The stored times a sync-key upsert moves only key cache clears and never reach the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.GetUpsertTargetTimestampsAsync",
        // Each glucose stream's first arrival feeds only the internal classification of readings as
        // live arrivals or imported history; no row of it reaches the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SensorGlucoseRepository.cs: SensorGlucoseRepository.GetStreamFirstArrivalsAsync",
        // A decomposer writes a re-sent record into its stored group whether or not the clamp hides it: the
        // group's correlation id, kinds and held legacy ids, and a status's stored extras, decide only which
        // group the record is written under, which kinds it drops and what it holds off. No row is answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.GetCorrelationIdsByLegacyIdAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.GetHeldLegacyIdsAsync",
        // A record that takes the place of a re-sent treatment's row deletes that row whether or not the clamp
        // hides it, as the upsert after it matches; nothing of it is answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.DeleteReplacedAsync",
        // A move stamps the reading it has just written, by id, though the edit dated it before the window; it returns only a count.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.StampNoEarlierAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanLegacyKeys.cs: StateSpanLegacyKeys.GetHeldLegacyIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetHeldLegacyIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetDeletedAfterReplacedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetStoredGroupRowsAsync",
        // The rows at a re-sent treatment's time decide only which stored treatment it is written over. The writer is
        // answered what it sent, under that treatment's id.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetStoredAtAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceStatusExtrasRepository.cs: DeviceStatusExtrasRepository.FindStoredAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceStatusExtrasRepository.cs: DeviceStatusExtrasRepository.StoredUnderIdsOfAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceStatusExtrasRepository.cs: DeviceStatusExtrasRepository.FindUploadedAsync",
        // The client ids held under a re-sent treatment's synthetic and content ids decide only the id it is
        // written under, and whether a user delete of its own record skips it; no row reaches the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetHeldClientIdsAsync",
        // A re-sent meal updates or drops the carbs keyed apart from its bolus whether or not the clamp hides
        // them. The read decides only which row is written or dropped; a hidden row is written by its id and
        // answered as the writer sent it, under that id.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/CarbIntakeRepository.cs: CarbIntakeRepository.GetGroupCarbsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/CarbIntakeRepository.cs: CarbIntakeRepository.UpdateStoredMealHalvesAsync",
        // An edit of a served food log may date its held copy before the window. Only the copy's id is read, to hand
        // it the food lines and food entries of the served row, which the writer read.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/CarbIntakeRepository.cs: CarbIntakeRepository.FoodLogRetirement.RetireAsync",
        // Whether a client's id names a food log a held copy replaced decides that its carbs are not stored again. The copy
        // itself is read under the clamp.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/CarbIntakeRepository.cs: CarbIntakeRepository.GetReplacedFoodLogsAsync",
        // Hands the food lines and food entries of one intake of a source to the one that holds the same carbs, both
        // named by id. Nothing is read, and the count only says whether anything was written.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/CarbIntakeRepository.cs: CarbIntakeRepository.HandOverFoodsAsync",
        // Takes the user's mark off deleted food logs that are live again in their other form. Nothing is read.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/FoodLogForms.cs: FoodLogForms.ReleaseFoodLogKeysAsync",
        // Whether a food log is live in its other form, as the restore's key check asks. No row is answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/FoodLogForms.cs: FoodLogForms.LiveFoodLogKeysAsync",
        // Who wrote the boluses of a group, and the group a deleted bolus was in, decide only whose the carbs of the
        // group are and which group a bolus is written back into. No row is answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/BolusRepository.cs: BolusRepository.GetGroupBolusesAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/BolusRepository.cs: BolusRepository.GetDeletedGroupsWithCarbsAsync",
        // The meal endpoint writes its carbs into the group of the bolus its sync key holds; a hidden bolus's id
        // is written, never answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/BolusRepository.cs: BolusRepository.GetCorrelationIdBySyncKeyAsync",
        // Matching's reads feed only its choice of group; no row read reaches the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/LinkedRecordTypes.cs: LinkedRecordTypes.LoadRecordInfoAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/LinkedRecordTypes.cs: LinkedRecordTypes.UnlinkedAsync",
    ];

    private static readonly AllowlistFence Callers = new(
        $"{Method} lifts the member history clamp", Allowed, AllowlistFence.Using(typeof(HistoryClampLiftExtensions), Method));

    [Fact]
    public void OnlyTheAllowlistLiftsTheClamp() => Callers.ShouldAdmitOnlyTheListed();

    [Fact]
    public void EveryAllowlistEntryStillCallsIt() => Callers.ShouldHaveNoStaleEntry();

    [Theory]
    [InlineData("using L = Nocturne.Infrastructure.Data.Extensions.HistoryClampLiftExtensions;\nclass C { object M(NocturneDbContext db) => L.WriteWithHistoryClampLiftedAsync(db); }")]
    [InlineData("using static Nocturne.Infrastructure.Data.Extensions.HistoryClampLiftExtensions;\nclass C { object M(NocturneDbContext db) => db.WriteWithHistoryClampLiftedAsync(); }")]
    [InlineData("using Nocturne.Infrastructure.Data.Extensions;\nclass C { object M(NocturneDbContext db) => db.WriteWithHistoryClampLiftedAsync(); }")]
    public void TheGuardSeesALiftHoweverItIsSpelt(string source) =>
        Callers.Unlisted(new SourceFile("src/X.cs", source), "global using Nocturne.Infrastructure.Data;").Should().Equal("src/X.cs: C.M");

    [Fact]
    public void AMethodOfTheSameNameOnAnotherTypeIsNotALift()
    {
        var found = Callers.FoundIn(new SourceFile(
            "src/X.cs", $"class Other {{ public void {Method}() {{ }} }} class C {{ void M(Other o) => o.{Method}(); }}"));

        found.Unbound.Should().BeEmpty();
        found.Members.Should().BeEmpty();
    }
}
