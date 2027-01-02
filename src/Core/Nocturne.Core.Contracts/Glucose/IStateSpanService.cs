using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Glucose;

/// <summary>
/// Domain service for <see cref="StateSpan"/> lifecycle operations.
/// State spans represent time-bounded device or therapy states such as temp basals,
/// profile switches, exercise sessions, and sensor data exclusions.
/// </summary>
/// <remarks>
/// The legacy Activity collection is stored as <see cref="StateSpan"/> records internally.
/// The <c>GetActivitiesAsync</c>, <c>GetActivityByIdAsync</c>, <c>CreateActivitiesAsync</c>,
/// <c>UpdateActivityAsync</c>, and <c>DeleteActivityAsync</c> overloads provide backward-compatible
/// access for callers that work with the v1 activities API.
/// </remarks>
/// <seealso cref="StateSpan"/>
/// <seealso cref="StateSpanCategory"/>
/// <seealso cref="IActivityService"/>
/// <seealso cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository"/>
public interface IStateSpanService
{
    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetStateSpansAsync"/>
    Task<IEnumerable<StateSpan>> GetStateSpansAsync(
        StateSpanCategory? category = null,
        string? state = null,
        DateTime? from = null,
        DateTime? to = null,
        string? source = null,
        bool? active = null,
        int count = 100,
        int skip = 0,
        bool descending = true,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetStateSpansInCategoriesAsync"/>
    Task<IEnumerable<StateSpan>> GetStateSpansInCategoriesAsync(
        IReadOnlyCollection<StateSpanCategory> categories,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active,
        int count,
        int skip,
        bool descending,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.CountStateSpansInCategoriesAsync"/>
    Task<int> CountStateSpansInCategoriesAsync(
        IReadOnlyCollection<StateSpanCategory> categories,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.CountStateSpansAsync"/>
    Task<int> CountStateSpansAsync(
        StateSpanCategory? category = null,
        string? state = null,
        DateTime? from = null,
        DateTime? to = null,
        string? source = null,
        bool? active = null,
        CancellationToken cancellationToken = default);

    /// <returns>State span if found, null otherwise</returns>
    Task<StateSpan?> GetStateSpanByIdAsync(
        string id,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.UpsertStateSpanAsync(StateSpan, WriteOrigin, CancellationToken)"/>
    Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.UpsertStateSpanAsync(StateSpan, IReadOnlySet{StateSpanCategory}, WriteOrigin, CancellationToken)"/>
    Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.BulkUpsertAsync"/>
    Task<IReadOnlyList<Nocturne.Core.Contracts.Repositories.StateSpanUpsert>> UpsertStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.UpdateStateSpansAsync"/>
    Task<IReadOnlyList<StateSpan?>> UpdateStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.WriteRefoldedPumpModeSpansAsync"/>
    Task WriteRefoldedPumpModeSpansAsync(
        IReadOnlyList<StateSpan> changed,
        IReadOnlyList<StateSpan> opened,
        WriteOrigin origin,
        Nocturne.Core.Contracts.Repositories.PumpFoldSpans spans = Nocturne.Core.Contracts.Repositories.PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.RewriteFromUpstreamAsync"/>
    Task<IReadOnlyList<string>> RewriteFromUpstreamAsync(
        string source,
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetStateSpansAroundAsync"/>
    Task<IReadOnlyList<StateSpan>> GetStateSpansAroundAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetStateSpansAroundPastClampAsync"/>
    Task<IReadOnlyList<StateSpan>> GetStateSpansAroundPastClampAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetResetPumpModeSpanAsync"/>
    Task<(DateTime Start, DateTime? End, bool Expired)?> GetResetPumpModeSpanAsync(string key, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetStateSpansKeyedAsync"/>
    Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetStateSpansKeyedOrEndingAsync"/>
    Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetStateSpansKeyedOrEndingPastClampAsync"/>
    Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingPastClampAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default);

    /// <returns>The spans deleted: the one named and every copy of its duplicate group, none when nothing was deleted.</returns>
    Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.DeleteStateSpanAsync(string, IReadOnlySet{StateSpanCategory}, WriteOrigin, CancellationToken)"/>
    Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.WithdrawStateSpanAsync"/>
    Task<IReadOnlyList<StateSpan>> WithdrawStateSpanAsync(
        string id,
        StateSpanCategory category,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.EraseWithdrawnAsync"/>
    Task<bool> EraseWithdrawnAsync(Guid recordId, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetDeletedPumpSuspensionsAsync"/>
    Task<IReadOnlySet<string>> GetDeletedPumpSuspensionsAsync(
        IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.RestoreEditedPumpSuspensionsAsync"/>
    Task<IReadOnlyList<RestoredPumpSuspension>> RestoreEditedPumpSuspensionsAsync(
        IReadOnlyCollection<string> keys, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetEndedByAPersonAsync"/>
    Task<IReadOnlySet<Guid>> GetEndedByAPersonAsync(
        IReadOnlyCollection<Guid> recordIds, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.IsPumpSuspensionCorrectedAsync"/>
    Task<bool> IsPumpSuspensionCorrectedAsync(
        IReadOnlyCollection<string> statusKeys, DateTime from, DateTime through, DateTime openSince, DateTime since,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The latest <paramref name="limit"/> temporary targets that ran between <paramref name="from"/> and
    /// <paramref name="to"/>, latest first, each with the end it ran to in place of the planned one
    /// (<see cref="TemporaryTargetRuns"/>). A cancel is not one of them.
    /// </summary>
    Task<IReadOnlyList<StateSpan>> GetTemporaryTargetRunsAsync(
        DateTime from, DateTime to, int limit, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetDeletedOverridesAsync"/>
    Task<IReadOnlyList<StateSpan>> GetDeletedOverridesAsync(
        IReadOnlyCollection<string?> sources, DateTime from, DateTime through, int around,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetTakenKeysAsync"/>
    Task<IReadOnlySet<string>> GetTakenKeysAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetDeletedStatusOverridesAsync"/>
    Task<IReadOnlyList<Nocturne.Core.Contracts.Repositories.DeletedStatusOverride>> GetDeletedStatusOverridesAsync(
        IReadOnlyCollection<StoredTombstone> snapshots,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.ResolveDeletedAsync"/>
    Task<IReadOnlyDictionary<Guid, Nocturne.Core.Contracts.Repositories.DeletedStateSpan>> ResolveDeletedAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.RestoreAsync"/>
    Task<StateSpan> RestoreStateSpanAsync(
        Guid id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.BulkRestoreAsync"/>
    Task<BulkRestoreResult<StateSpan>> BulkRestoreStateSpansAsync(
        IEnumerable<Guid> ids,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.UpdateStateSpanAsync(string, StateSpan, WriteOrigin, CancellationToken)"/>
    Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.UpdateStateSpanAsync(string, StateSpan, IReadOnlySet{StateSpanCategory}, WriteOrigin, CancellationToken)"/>
    Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetActiveAtAsync"/>
    Task<StateSpan?> GetActiveAtAsync(
        StateSpanCategory category,
        string? state,
        DateTime at,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.IsOverrunAtAsync"/>
    Task<bool> IsOverrunAtAsync(
        StateSpanCategory category,
        string? state,
        DateTime at,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetOpenAtAsync"/>
    Task<IReadOnlyList<StateSpan>> GetOpenAtAsync(
        StateSpanCategory category,
        DateTime at,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.GetAllCopiesAsync"/>
    Task<IReadOnlyList<StateSpan>> GetAllCopiesAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime? to,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get activities stored as StateSpans for v1 API compatibility, those starting within
    /// [<paramref name="from"/>, <paramref name="to"/>], a <c>null</c> bound being none
    /// </summary>
    /// <returns>Collection of activities, newest first</returns>
    Task<IEnumerable<Activity>> GetActivitiesAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default);

    /// <summary>The number of activities <see cref="GetActivitiesAsync"/> returns with no page.</summary>
    Task<int> CountActivitiesAsync(DateTime? from, DateTime? to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the latest start timestamp across activity-category state spans written by
    /// <paramref name="source"/>, or <c>null</c> when it has written none at or before
    /// <paramref name="notAfter"/> (<see cref="DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    Task<DateTime?> GetLatestActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the latest start timestamp across the state spans written by <paramref name="source"/>
    /// outside the activity categories, or <c>null</c> when it has written none at or before
    /// <paramref name="notAfter"/> (<see cref="DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    Task<DateTime?> GetLatestNonActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default);

    /// <inheritdoc cref="Repositories.IStateSpanRepository.GetOpenFromSourceAsync"/>
    Task<IReadOnlyDictionary<string, DateTime>> GetOpenFromSourceAsync(
        string source,
        StateSpanCategory category,
        CancellationToken cancellationToken = default);

    /// <returns>Activity if found, null otherwise</returns>
    Task<Activity?> GetActivityByIdAsync(
        string id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores each activity as a <see cref="StateSpan"/> and returns the activities as stored. An activity whose
    /// original id the user deleted is neither written nor returned.
    /// </summary>
    Task<BulkWrite<Activity>> CreateActivitiesAsync(
        IEnumerable<Activity> activities,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Update an existing activity (stored as StateSpan)
    /// </summary>
    /// <returns>Updated activity if successful, null otherwise</returns>
    Task<Activity?> UpdateActivityAsync(
        string id,
        Activity activity,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete an activity (stored as StateSpan), with every other copy in its duplicate group
    /// </summary>
    /// <returns>
    /// The activity ids deleted: <paramref name="id"/> as given, then the copies'. Empty if not found.
    /// </returns>
    Task<IReadOnlyList<string>> DeleteActivityAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default);
}
