namespace Nocturne.API.Tests.Infrastructure;

/// <summary>
/// <c>HistoryClampLiftExtensions.WriteWithHistoryClampLiftedAsync</c> runs a statement as an
/// unclamped reader would, so it is limited to the members listed here; its remarks say what a lifted
/// write may reach. A new caller is added here deliberately or not at all.
/// </summary>
/// <remarks>
/// The <c>NocturneDbContext.SaveChangesAsync</c> entry is not one write but all of them: every save
/// by a clamped reader that only inserts runs lifted, wherever it is made. That is safe while an
/// insert can return nothing but the row it wrote, which <see cref="HistoryClampLiftPremiseTests"/>
/// holds: no <c>ON CONFLICT</c> (which would update and return an existing row), no trigger, and no
/// column default but a literal or the clock.
/// </remarks>
[Trait("Category", "Unit")]
public class HistoryClampLiftAllowlistTests
{
    private const string Method = "WriteWithHistoryClampLiftedAsync";

    private static readonly string[] Allowed =
    [
        "src/Infrastructure/Nocturne.Infrastructure.Data/NocturneDbContext.cs: NocturneDbContext.SaveChangesAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/AuditedBulkDeleteExtensions.cs: AuditedBulkDeleteExtensions.SoftDeleteRowsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.DeriveFlagsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.HiddenRowsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.LiveIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.LiveSpanEndsAsync",
        // When a group's members arrived and which are live only decide whether its primary is stamped and sent
        // again; no row read reaches the caller, which reads the primaries back through its own clamp.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.ReidentifiedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.SaveHiddenAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/DuplicateGroupPrimaries.cs: DuplicateGroupPrimaries.TouchAsync",
        // The hidden mark of the inferred sensor starts is the tenant's, set by its settings write: a clamped writer
        // marks the starts its clamp hides from it too. It returns only a count.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/InferredSensorSessionVisibility.cs: InferredSensorSessionVisibility.SetInferredSensorSessionsHiddenAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/GlucoseStreamFlags.cs: GlucoseStreamFlags.AfterRowsChangedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/GlucoseStreamFlags.cs: GlucoseStreamFlags.RecomputeAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/SoftDeleteRestoreExtensions.cs: SoftDeleteRestoreExtensions.FindLiveKeyClashesAsync",
        // The copies of a reopened span's group the clamp hides only decide whether the reopen is held; they are
        // read untracked and never written or answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/StateSpanSupersessionExtensions.cs: StateSpanSupersessionExtensions.HiddenMembersAsync",
        // A copy a release reopened, which the clamp may hide, is given back the end it had before the release, by
        // statement; the release answers it only to the upload that tracks it.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/StateSpanSupersessionExtensions.cs: StateSpanSupersessionExtensions.HoldReleasedCopiesAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/StateSpanSupersessionExtensions.cs: StateSpanSupersessionExtensions.ReopenSupersededAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Extensions/StateSpanSupersessionExtensions.cs: StateSpanSupersessionExtensions.SupersedeByArrivedAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/DndWindowRepository.cs: DndWindowRepository.ClearedBeforeTheClampAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/DndWindowRepository.cs: DndWindowRepository.CreateAsync",
        // Deleting an account erases the notices that name it, which the clamp hides once old or archived. The
        // erased notices go back only to be broadcast to the person who held each.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SubjectRepository.cs: SubjectRepository.ScrubTenantRowsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/TrackerRepository.cs: TrackerRepository.CompleteInstanceAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetSentUpstreamAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.StampAsync",
        // A keyed upsert finds the row its key holds even when the clamp hides it, since the unique index spans
        // the tenant, and overwrites it with the writer's record. The answer carries only what the writer sent.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/ActivityRecordRepository.cs: ActivityRecordRepository.WriteHealthSeriesAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/ActivityRecordRepository.cs: ActivityRecordRepository.ResolveAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/Health/HealthSeriesRepository.cs: HealthSeriesRepository.UpsertAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SleepSessionRepository.cs: SleepSessionRepository.SaveAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SleepSessionRepository.cs: SleepSessionRepository.UpsertSessionAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.LoadHiddenGoverningSpansAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanRepository.cs: StateSpanRepository.UpsertBatchAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SystemEventRepository.cs: SystemEventRepository.HiddenRowsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/SystemEventRepository.cs: SystemEventRepository.SaveBatchAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.SplitUpsertsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.UpsertAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.SplitLegacyIdUpdatesAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.UpsertSplit.SaveAsync",
        // The unique legacy-id index spans the tenant, so an insert checks the ids hidden rows hold; the
        // check only decides whether to insert, and returns no row.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.BlockingLegacyIdsAsync",
        // The unique sync-key index spans the tenant, so a legacy-id upsert that re-attributes a row checks the
        // keys hidden rows hold; the check only decides which key the row keeps, and returns no row.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.KeepSyncKeysHeldElsewhereAsync",
        // A status's extras row and sensor state report are held off a re-send by the correlation id their
        // group's stored rows hold, hidden or not; the check only decides whether to insert, and returns no row.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceStatusExtrasRepository.cs: DeviceStatusExtrasRepository.BlockingCorrelationIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SensorStateReportRepository.cs: SensorStateReportRepository.SplitUpsertsAsync",
        // The meal endpoint's recreation check agrees with the lifted sync-key match it guards; it returns a
        // bool the write's own refusal already gives.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.IsRecreationBlockedAsync",
        // The stored times a sync-key upsert moves only key cache clears and never reach the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SyncUpsertRepositoryBase.cs: SyncUpsertRepositoryBase.GetUpsertTargetTimestampsAsync",
        // Each glucose stream's first arrival feeds only replay's internal classification of readings as
        // live arrivals or imported history; no row of it reaches the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/SensorGlucoseRepository.cs: SensorGlucoseRepository.GetStreamFirstArrivalsAsync",
        // A decomposer writes a re-sent record into its stored group whether or not the clamp hides it: the
        // group's correlation id, kinds and held legacy ids, and a status's stored extras, decide only which
        // group the record is written under, which kinds it drops and what it holds off. No row is answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.GetCorrelationIdsByLegacyIdAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/V4RepositoryBase.cs: V4RepositoryBase.GetHeldLegacyIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/StateSpanLegacyKeys.cs: StateSpanLegacyKeys.GetHeldLegacyIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetHeldLegacyIdsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetStoredGroupRowsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DeviceStatusExtrasRepository.cs: DeviceStatusExtrasRepository.FindStoredAsync",
        // The client ids held under a re-sent treatment's synthetic and content ids decide only the id it is
        // written under, and whether a user delete of its own record skips it; no row reaches the caller.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/DecomposedTreatmentKeys.cs: DecomposedTreatmentKeys.GetHeldClientIdsAsync",
        // A re-sent meal updates or drops the carbs keyed apart from its bolus whether or not the clamp hides
        // them. The read decides only which row is written or dropped; a hidden row is written by its id and
        // answered as the writer sent it, under that id.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/CarbIntakeRepository.cs: CarbIntakeRepository.GetGroupCarbsAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/CarbIntakeRepository.cs: CarbIntakeRepository.UpdateHiddenMealHalvesAsync",
        // The meal endpoint writes its carbs into the group of the bolus its sync key holds; a hidden bolus's id
        // is written, never answered.
        "src/Infrastructure/Nocturne.Infrastructure.Data/Repositories/V4/BolusRepository.cs: BolusRepository.GetCorrelationIdBySyncKeyAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/LinkedRecordTypes.cs: LinkedRecordTypes.LoadRecordInfoAsync",
        "src/Infrastructure/Nocturne.Infrastructure.Data/Services/Deduplication/LinkedRecordTypes.cs: LinkedRecordTypes.UnlinkedAsync",
    ];

    private static readonly IReadOnlyList<string> Callers = Scan();

    [Fact]
    public void OnlyTheAllowlistLiftsTheClamp()
    {
        Callers.Except(Allowed).Should().BeEmpty(
            $"{Method} lifts the member history clamp; allowlist a new caller here deliberately");
    }

    [Fact]
    public void EveryAllowlistEntryStillCallsIt()
    {
        Allowed.Except(Callers).Should().BeEmpty("a stale entry would silently cover a future call in that member");
    }

    private static List<string> Scan() =>
        RepoSources.Src.SelectMany(source => SourceMentions.Calling(source, [Method])).ToList();
}
