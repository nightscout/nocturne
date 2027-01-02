using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Connectors.Core.Interfaces;

public interface IMetadataPublisher
{
    Task<bool> PublishProfilesAsync(
        IEnumerable<Profile> profiles,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a live profile of <paramref name="source"/> is stored. A read that fails throws, so a caller never
    /// takes the failure for a source with no stored profile.
    /// </summary>
    Task<bool> HoldsProfileAsync(string source, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every live basal schedule that <paramref name="source"/> stored for a profile in
    /// <paramref name="profileNames"/>, each keyed by its document and name (<see cref="LegacyIdCase.DocumentKey"/>).
    /// A read that fails throws, so a caller never takes the failure for a source with no stored schedules.
    /// </summary>
    Task<IReadOnlyList<BasalSchedule>> GetStoredBasalSchedulesAsync(
        string source,
        IReadOnlyCollection<string> profileNames,
        CancellationToken cancellationToken = default);

    Task<bool> PublishFoodAsync(
        IEnumerable<Food> foods,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConnectorFoodEntry>?> PublishConnectorFoodEntriesAsync(
        IEnumerable<ConnectorFoodEntryImport> entries,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every stored food entry of <paramref name="source"/> that is not deleted, by its external entry id. A
    /// read that fails throws, so a caller never takes the failure for a source with no stored entries.
    /// </summary>
    Task<IReadOnlyDictionary<string, StoredFoodEntry>> GetStoredFoodEntriesAsync(
        string source,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="IConnectorFoodEntryRepository.GetTakenIdsAsync"/>
    Task<IReadOnlyDictionary<string, string?>> GetTakenFoodEntryIdsAsync(
        string source,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Each of <paramref name="mealNames"/> as a food entry published with it holds it, to compare it with a stored one.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetMealNamesAsStoredAsync(
        IReadOnlyCollection<string> mealNames,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The food entries of <paramref name="source"/> among <paramref name="externalEntryIds"/> that are linked to
    /// a live carb intake, with the legacy id of that intake, null when it has none. A read that fails throws.
    /// </summary>
    Task<IReadOnlyDictionary<string, string?>> GetLinkedCarbIntakesAsync(
        IReadOnlyCollection<string> externalEntryIds,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The food entries of <paramref name="source"/> stored under <paramref name="externalEntryIds"/>, a deleted one
    /// included. A read that fails throws, as for <see cref="GetStoredFoodEntriesAsync"/>.
    /// </summary>
    Task<IReadOnlyList<ConnectorFoodEntry>> GetFoodEntriesByIdAsync(
        IReadOnlyCollection<string> externalEntryIds,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The external entry ids of the food entries <see cref="ReconcileConnectorFoodEntriesAsync"/> would
    /// withdraw, or <c>null</c> if they could not be read.
    /// </summary>
    Task<IReadOnlyList<string>?> FindMissingConnectorFoodEntriesAsync(
        IEnumerable<string> presentExternalEntryIds,
        DateTimeOffset from,
        DateTimeOffset to,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Withdraws pending food entries in <paramref name="from"/>..<paramref name="to"/> that
    /// <paramref name="presentExternalEntryIds"/> does not mention. Call only after reading the source
    /// exhaustively: absence from a partial read is not evidence of a deletion, and an incomplete list
    /// withdraws every entry it omitted.
    /// </summary>
    /// <returns>The number of entries withdrawn, or <c>null</c> if reconciliation failed.</returns>
    Task<int?> ReconcileConnectorFoodEntriesAsync(
        IEnumerable<string> presentExternalEntryIds,
        DateTimeOffset from,
        DateTimeOffset to,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Withdraws the food entries of <paramref name="source"/> under <paramref name="externalEntryIds"/>, which
    /// the source says that it deleted, with their match suggestions.
    /// </summary>
    /// <returns>The number of entries withdrawn. A failure of the store is thrown.</returns>
    Task<int> WithdrawConnectorFoodEntriesAsync(
        string source,
        IReadOnlySet<string> externalEntryIds,
        CancellationToken cancellationToken = default);

    Task<bool> PublishActivityAsync(
        IEnumerable<Activity> activities,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes activities a source may already have delivered: one never stored is created, and one the
    /// source has changed since it was stored is written again. An edit made in Nocturne stays until the
    /// source changes the activity, and nothing the user deleted comes back.
    /// </summary>
    /// <returns>How many were written, or null when the write failed.</returns>
    Task<int?> PublishRecentActivityAsync(
        IEnumerable<Activity> activities,
        string source,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The ids of the activities <paramref name="source"/> has stored with a time in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that time.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredActivityIdsAsync(
        string source,
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes <paramref name="source"/>'s activities under <paramref name="ids"/> as a system sweep, so
    /// the source can publish them again should they reappear. Other sources' activities are left alone.
    /// </summary>
    /// <returns>How many activities were deleted.</returns>
    Task<int> DeleteActivityAsync(
        string source,
        IReadOnlySet<string> ids,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="DeleteActivityAsync"/>, for activities <paramref name="source"/> deleted that are stored as state
    /// spans. One a person edited stays.
    /// </summary>
    /// <returns>How many activities were deleted. A failure of the store is thrown.</returns>
    Task<int> WithdrawActivitiesAsync(
        string source,
        IReadOnlySet<string> ids,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes the body weights of <paramref name="source"/> under <paramref name="ids"/>, uuids it gave them, that it
    /// deleted, as a system sweep, so it can publish them again. One a person edited stays.
    /// </summary>
    /// <returns>How many were deleted. A failure of the store is thrown.</returns>
    Task<int> WithdrawBodyWeightsAsync(
        string source,
        IReadOnlySet<string> ids,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="WithdrawBodyWeightsAsync"/>
    /// <summary>As <see cref="WithdrawBodyWeightsAsync"/>, for step counts.</summary>
    Task<int> WithdrawStepCountsAsync(
        string source,
        IReadOnlySet<string> ids,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="WithdrawBodyWeightsAsync"/>
    /// <summary>As <see cref="WithdrawBodyWeightsAsync"/>, for heart rates.</summary>
    Task<int> WithdrawHeartRatesAsync(
        string source,
        IReadOnlySet<string> ids,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the system events of <paramref name="source"/> under <paramref name="originalIds"/>, because the source
    /// deleted them. No page of the app edits one, and the store keeps no mark of an API client's write.
    /// </summary>
    /// <returns>How many were deleted. A failure of the store is thrown.</returns>
    Task<int> WithdrawSystemEventsAsync(
        string source,
        IReadOnlySet<string> originalIds,
        CancellationToken cancellationToken = default);

    Task<bool> PublishStateSpansAsync(
        IEnumerable<StateSpan> stateSpans,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// The state spans of <paramref name="category"/> that <paramref name="source"/> stored and that have
    /// not ended, by legacy id, each with its start.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetOpenStateSpansAsync(
        string source,
        StateSpanCategory category,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live state spans stored under any of <paramref name="originalIds"/>, whatever their source and category:
    /// the rows a publish of those ids writes over.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Withdraws the live state spans <paramref name="source"/> stored under <paramref name="originalIds"/>, because the
    /// source deleted the records that reported them as <paramref name="category"/>. One that a person moved to another
    /// category stays.
    /// </summary>
    /// <returns>How many spans were withdrawn.</returns>
    Task<int> WithdrawStateSpansAsync(
        string source,
        StateSpanCategory category,
        IReadOnlySet<string> originalIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Those of <paramref name="originalIds"/> that a live state span of any category or source holds, or that a span
    /// a person deleted held. A publish of one of the others stores a new span.
    /// </summary>
    Task<IReadOnlySet<string>> GetTakenStateSpanKeysAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Upserts the active-program readings a connector reports as effective
    /// <see cref="ProfileActivation"/>s, keyed by their <see cref="ProfileActivation.SyncIdentifier"/>.
    /// </summary>
    Task<bool> PublishProfileActivationsAsync(
        IEnumerable<ProfileActivation> activations,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    Task<bool> PublishSystemEventsAsync(
        IEnumerable<SystemEvent> systemEvents,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    Task<bool> PublishNotesAsync(
        IEnumerable<Note> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Upserts body-weight measurements. A record matches a stored one by its sync identifier, else by
    /// its <see cref="BodyWeight.Id"/>, so re-syncs update in place rather than duplicating.
    /// </summary>
    Task<bool> PublishBodyWeightsAsync(
        IEnumerable<BodyWeight> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Upserts step-count records. A record matches a stored one by its sync identifier, else by its
    /// <see cref="StepCount.Id"/>, so re-syncs update in place rather than duplicating.
    /// </summary>
    Task<bool> PublishStepCountsAsync(
        IEnumerable<StepCount> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Upserts heart-rate records. A record matches a stored one by its sync identifier, else by its
    /// <see cref="HeartRate.Id"/>, so re-syncs update in place rather than duplicating.
    /// </summary>
    Task<bool> PublishHeartRatesAsync(
        IEnumerable<HeartRate> records,
        string source,
        WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Upserts sleep sessions, keyed by <see cref="SleepSession.Source"/> and
    /// <see cref="SleepSession.OriginalId"/> so re-syncs replace a session in place rather than
    /// duplicating it. A session the user deleted is left out.
    /// </summary>
    Task<bool> PublishSleepSessionsAsync(
        IEnumerable<SleepSession> records,
        string source,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the timestamp of the most recent activity record written by
    /// <paramref name="source"/>, used by connectors to resume catch-up from where they left off,
    /// or <c>null</c> when this source has written none at or before <paramref name="notAfter"/>.
    /// </summary>
    /// <param name="source">The connector data source (e.g. <c>nightscout-connector</c>).</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<DateTime?> GetLatestActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the start of the most recent state span <paramref name="source"/> published through
    /// <see cref="PublishStateSpansAsync"/>, or <c>null</c> when it has published none at or before
    /// <paramref name="notAfter"/>. Activity spans share the table but not this watermark; see
    /// <see cref="GetLatestActivityTimestampAsync"/>.
    /// </summary>
    /// <param name="source">The connector data source (e.g. <c>nocturne-remote-connector</c>).</param>
    /// <param name="notAfter">Records dated later are not read (<see cref="DeviceClockSkew.LatestCredible"/>).</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<DateTime?> GetLatestStateSpanTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);
}
