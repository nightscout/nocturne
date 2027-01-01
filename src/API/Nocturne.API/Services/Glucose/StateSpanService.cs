using Nocturne.API.Helpers;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.Glucose;

/// <summary>
/// Domain service for <see cref="StateSpan"/> operations including
/// <see cref="Activity"/> compatibility methods that map activities to/from
/// <see cref="StateSpan"/> records via <see cref="ActivityStateSpanMapper"/>.
/// </summary>
/// <seealso cref="IStateSpanService"/>
/// <seealso cref="IStateSpanRepository"/>
/// <seealso cref="ActivityStateSpanMapper"/>
/// <seealso cref="ActivityService"/>
/// <seealso cref="StateSpanCategory"/>
public class StateSpanService : IStateSpanService
{
    private readonly IStateSpanRepository _repository;
    private readonly ILogger<StateSpanService> _logger;
    private readonly IUpstreamDeletion<Activity>? _upstreamDeletion;

    /// <summary>
    /// Initializes a new instance of <see cref="StateSpanService"/>.
    /// </summary>
    /// <param name="repository">The state span repository for data access.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="upstreamDeletion">None where no write-back connector is installed.</param>
    public StateSpanService(
        IStateSpanRepository repository,
        ILogger<StateSpanService> logger,
        IUpstreamDeletion<Activity>? upstreamDeletion = null)
    {
        _repository = repository;
        _logger = logger;
        _upstreamDeletion = upstreamDeletion;
    }

    /// <inheritdoc />
    public async Task<IEnumerable<StateSpan>> GetStateSpansAsync(
        StateSpanCategory? category = null,
        string? state = null,
        DateTime? from = null,
        DateTime? to = null,
        string? source = null,
        bool? active = null,
        int count = 100,
        int skip = 0,
        bool descending = true,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Getting state spans with category: {Category}, state: {State}, from: {From}, to: {To}, source: {Source}, active: {Active}, count: {Count}, skip: {Skip}",
            category, state, from, to, source, active, count, skip);

        return await _repository.GetStateSpansAsync(
            category, state, from, to, source, active, count, skip, descending, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IEnumerable<StateSpan>> GetStateSpansInCategoriesAsync(
        IReadOnlyCollection<StateSpanCategory> categories,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active,
        int count,
        int skip,
        bool descending,
        CancellationToken cancellationToken = default)
        => _repository.GetStateSpansInCategoriesAsync(
            categories, state, from, to, source, active, count, skip, descending, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountStateSpansInCategoriesAsync(
        IReadOnlyCollection<StateSpanCategory> categories,
        string? state,
        DateTime? from,
        DateTime? to,
        string? source,
        bool? active,
        CancellationToken cancellationToken = default)
        => _repository.CountStateSpansInCategoriesAsync(
            categories, state, from, to, source, active, cancellationToken);

    /// <inheritdoc />
    public async Task<int> CountStateSpansAsync(
        StateSpanCategory? category = null,
        string? state = null,
        DateTime? from = null,
        DateTime? to = null,
        string? source = null,
        bool? active = null,
        CancellationToken cancellationToken = default)
    {
        return await _repository.CountStateSpansAsync(
            category, state, from, to, source, active, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StateSpan?> GetStateSpanByIdAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Getting state span by ID: {Id}", LogText.Sanitize(id));

        return await _repository.GetStateSpanByIdAsync(id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Upserting state span with OriginalId: {OriginalId}, Category: {Category}",
            stateSpan.OriginalId, stateSpan.Category);

        return await _repository.UpsertStateSpanAsync(stateSpan, origin, cancellationToken);
    }

    /// <inheritdoc />
    public Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
        => _repository.UpsertStateSpanAsync(stateSpan, writable, origin, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpanUpsert>> UpsertStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        if (stateSpans.Count == 0)
            return [];

        return await _repository.BulkUpsertAsync(stateSpans, origin, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan?>> UpdateStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        return await _repository.UpdateStateSpansAsync(stateSpans, origin, cancellationToken);
    }

    /// <inheritdoc />
    public Task WriteRefoldedPumpModeSpansAsync(
        IReadOnlyList<StateSpan> changed,
        IReadOnlyList<StateSpan> opened,
        WriteOrigin origin,
        PumpFoldSpans spans = PumpFoldSpans.Suspensions,
        CancellationToken cancellationToken = default)
        => _repository.WriteRefoldedPumpModeSpansAsync(changed, opened, origin, spans, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> RewriteFromUpstreamAsync(
        string source,
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        return await _repository.RewriteFromUpstreamAsync(source, stateSpans, origin, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetStateSpansAroundAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken = default)
        => _repository.GetStateSpansAroundAsync(category, from, through, followingSources, following, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetStateSpansAroundPastClampAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime through,
        IReadOnlyCollection<string?> followingSources,
        int following,
        CancellationToken cancellationToken = default)
        => _repository.GetStateSpansAroundPastClampAsync(category, from, through, followingSources, following, cancellationToken);

    /// <inheritdoc />
    public Task<(DateTime Start, DateTime? End, bool Expired)?> GetResetPumpModeSpanAsync(string key, CancellationToken cancellationToken = default)
        => _repository.GetResetPumpModeSpanAsync(key, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default)
        => _repository.GetStateSpansKeyedOrEndingAsync(category, originalIds, endingAt, firstSuspensionAfter, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedAsync(
        IReadOnlyCollection<string> originalIds, CancellationToken cancellationToken = default)
        => _repository.GetStateSpansKeyedAsync(originalIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingPastClampAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default)
        => _repository.GetStateSpansKeyedOrEndingPastClampAsync(category, originalIds, endingAt, firstSuspensionAfter, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Deleting state span with ID: {Id}", LogText.Sanitize(id));

        return await _upstreamDeletion.AroundAsync(
            id, () => _repository.DeleteStateSpanAsync(id, origin, cancellationToken), spans => spans.Count > 0, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
        => _upstreamDeletion.AroundAsync(
            id, () => _repository.DeleteStateSpanAsync(id, writable, origin, cancellationToken), spans => spans.Count > 0, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> WithdrawStateSpanAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
        => _repository.WithdrawStateSpanAsync(id, origin, cancellationToken);

    /// <inheritdoc />
    public Task<bool> EraseWithdrawnAsync(Guid recordId, CancellationToken cancellationToken = default)
        => _repository.EraseWithdrawnAsync(recordId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlySet<string>> GetDeletedPumpSuspensionsAsync(
        IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
        => _repository.GetDeletedPumpSuspensionsAsync(keys, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<RestoredPumpSuspension>> RestoreEditedPumpSuspensionsAsync(
        IReadOnlyCollection<string> keys, WriteOrigin origin, CancellationToken cancellationToken = default)
        => _repository.RestoreEditedPumpSuspensionsAsync(keys, origin, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlySet<Guid>> GetEndedByAPersonAsync(
        IReadOnlyCollection<Guid> recordIds, CancellationToken cancellationToken = default)
        => _repository.GetEndedByAPersonAsync(recordIds, cancellationToken);

    /// <inheritdoc />
    public Task<bool> IsPumpSuspensionCorrectedAsync(
        IReadOnlyCollection<string> statusKeys, DateTime from, DateTime through, DateTime openSince, DateTime since,
        CancellationToken cancellationToken = default)
        => _repository.IsPumpSuspensionCorrectedAsync(statusKeys, from, through, openSince, since, cancellationToken);

    /// <inheritdoc />
    /// <remarks>Reads on past <paramref name="to"/>, as a target that starts there can have ended one inside it.</remarks>
    public async Task<IReadOnlyList<StateSpan>> GetTemporaryTargetRunsAsync(
        DateTime from, DateTime to, int limit, CancellationToken cancellationToken = default)
    {
        var spans = await _repository.GetByCategories([StateSpanCategory.TemporaryTarget], from, to: null, cancellationToken);
        var ran = TemporaryTargetRuns.Of(spans[StateSpanCategory.TemporaryTarget])
            .Where(run => run.Span.StartTimestamp <= to && (run.EndMills is null || run.EndMills >= from.ToMills()))
            .Reverse().Take(limit).ToList();
        foreach (var (span, end) in ran)
            span.EndTimestamp = end?.ToUtcDateTime();
        return [.. ran.Select(run => run.Span)];
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetDeletedOverridesAsync(
        IReadOnlyCollection<string?> sources, DateTime from, DateTime through, int around,
        CancellationToken cancellationToken = default)
        => _repository.GetDeletedOverridesAsync(sources, from, through, around, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlySet<string>> GetTakenKeysAsync(
        IReadOnlyCollection<string> originalIds,
        CancellationToken cancellationToken = default)
        => _repository.GetTakenKeysAsync(originalIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Guid, DeletedStateSpan>> ResolveDeletedAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken = default)
        => _repository.ResolveDeletedAsync(ids, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<DeletedStatusOverride>> GetDeletedStatusOverridesAsync(
        IReadOnlyCollection<StoredTombstone> snapshots,
        CancellationToken cancellationToken = default)
        => _repository.GetDeletedStatusOverridesAsync(snapshots, cancellationToken);

    /// <inheritdoc />
    public async Task<StateSpan> RestoreStateSpanAsync(
        Guid id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        return await _repository.RestoreAsync(id, origin, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BulkRestoreResult<StateSpan>> BulkRestoreStateSpansAsync(
        IEnumerable<Guid> ids,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        return await _repository.BulkRestoreAsync(ids, origin, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Updating state span with ID: {Id}, Category: {Category}",
            LogText.Sanitize(id), stateSpan.Category);

        return await _repository.UpdateStateSpanAsync(id, stateSpan, origin, cancellationToken);
    }

    /// <inheritdoc />
    public Task<StateSpan?> UpdateStateSpanAsync(
        string id,
        StateSpan stateSpan,
        IReadOnlySet<StateSpanCategory> writable,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
        => _repository.UpdateStateSpanAsync(id, stateSpan, writable, origin, cancellationToken);

    /// <inheritdoc />
    public async Task<StateSpan?> GetActiveAtAsync(
        StateSpanCategory category,
        string? state,
        DateTime at,
        CancellationToken cancellationToken = default)
    {
        return await _repository.GetActiveAtAsync(category, state, at, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> IsOverrunAtAsync(
        StateSpanCategory category,
        string? state,
        DateTime at,
        CancellationToken cancellationToken = default) =>
        _repository.IsOverrunAtAsync(category, state, at, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetOpenAtAsync(
        StateSpanCategory category,
        DateTime at,
        CancellationToken cancellationToken = default) =>
        _repository.GetOpenAtAsync(category, at, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<StateSpan>> GetAllCopiesAsync(
        StateSpanCategory category,
        DateTime from,
        DateTime? to,
        CancellationToken cancellationToken = default)
        => _repository.GetAllCopiesAsync(category, from, to, cancellationToken);

    #region Activity Compatibility Methods

    /// <inheritdoc />
    public async Task<IEnumerable<Activity>> GetActivitiesAsync(
        int count = 10,
        int skip = 0,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Getting activities with count: {Count}, skip: {Skip}",
            count, skip);

        // Get Activity StateSpans from repository
        var stateSpans = await _repository.GetActivityStateSpansAsync(
            count: count,
            skip: skip,
            from: from,
            to: to,
            cancellationToken: cancellationToken);

        // Convert each StateSpan to an Activity using the mapper
        var activities = stateSpans
            .Select(ActivityStateSpanMapper.ToActivity)
            .Where(a => a != null)
            .Cast<Activity>()
            .ToList();

        _logger.LogDebug("Converted {Count} state spans to activities", activities.Count);

        return activities;
    }

    /// <inheritdoc />
    public Task<int> CountActivitiesAsync(DateTime? from, DateTime? to, CancellationToken cancellationToken = default) =>
        _repository.CountActivityStateSpansAsync(from, to, cancellationToken);

    /// <inheritdoc />
    public Task<DateTime?> GetLatestActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => _repository.GetLatestActivityTimestampAsync(source, notAfter, cancellationToken);

    /// <inheritdoc />
    public Task<DateTime?> GetLatestNonActivityTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default)
        => _repository.GetLatestNonActivityTimestampAsync(source, notAfter, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTime>> GetOpenFromSourceAsync(
        string source,
        StateSpanCategory category,
        CancellationToken cancellationToken = default)
        => _repository.GetOpenFromSourceAsync(source, category, cancellationToken);

    /// <inheritdoc />
    public async Task<Activity?> GetActivityByIdAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Getting activity by ID: {Id}", LogText.Sanitize(id));

        var stateSpan = await _repository.GetActivityStateSpanByIdAsync(id, cancellationToken);

        if (stateSpan == null)
            return null;

        return ActivityStateSpanMapper.ToActivity(stateSpan);
    }

    /// <inheritdoc />
    public async Task<BulkWrite<Activity>> CreateActivitiesAsync(
        IEnumerable<Activity> activities,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        var activityList = activities.ToList();
        _logger.LogDebug("Creating {Count} activities", activityList.Count);

        // Convert activities to StateSpans
        var stateSpans = activityList.Select(ActivityStateSpanMapper.ToStateSpan).ToList();

        using var restated = DecomposerBase.OpenRestatedScope(stateSpans.Select(s => s.OriginalId));
        var createdSpans = await _repository.CreateActivitiesAsStateSpansAsync(
            stateSpans,
            origin,
            cancellationToken);

        var activityOf = new Dictionary<StateSpan, Activity>(ReferenceEqualityComparer.Instance);
        foreach (var span in createdSpans)
            if (ActivityStateSpanMapper.ToActivity(span) is { } activity)
                activityOf[span] = activity;

        // Stryker disable once Statement,String : a debug trace line, not behaviour
        _logger.LogDebug("Successfully created {Count} activities", activityOf.Count);

        var kept = createdSpans.SpansKept
            .Select(k => new KeptSpan<Activity>(k.Position, SentAs(k.Record), k.Stored)).OrderBy(k => k.Position).ToList();
        var answer = Stored(createdSpans);
        foreach (var span in kept)
            answer.Insert(span.Position, span.Record);

        return new BulkWrite<Activity>(answer, createdSpans.SkippedDeleted)
        {
            SpansKept = kept,
            Updated = Stored(createdSpans.Updated),
            Unchanged = Stored(createdSpans.Unchanged),
            Rejected = [.. createdSpans.Rejected.Select(r => new BulkWriteRejection<Activity>(r.Index, activityList[r.Index], r.Reason))],
        };

        Activity SentAs(StateSpan span) => activityList[stateSpans.FindIndex(sent => ReferenceEquals(sent, span))];

        List<Activity> Stored(IEnumerable<StateSpan> spans) =>
            [.. spans.Where(activityOf.ContainsKey).Select(span => activityOf[span])];
    }

    /// <inheritdoc />
    public async Task<Activity?> UpdateActivityAsync(
        string id,
        Activity activity,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Updating activity with ID: {Id}", LogText.Sanitize(id));

        // Convert activity to StateSpan
        var stateSpan = ActivityStateSpanMapper.ToStateSpan(activity);

        // Update the StateSpan
        var updatedSpan = await _repository.UpdateActivityStateSpanAsync(
            id,
            stateSpan,
            origin,
            cancellationToken);

        if (updatedSpan == null)
            return null;

        _logger.LogDebug("Successfully updated activity with ID: {Id}", LogText.Sanitize(id));

        return ActivityStateSpanMapper.ToActivity(updatedSpan);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> DeleteActivityAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Deleting activity with ID: {Id}", LogText.Sanitize(id));

        var deleted = await _upstreamDeletion.AroundAsync(
            id, () => _repository.DeleteActivityStateSpanAsync(id, origin, cancellationToken), spans => spans.Count > 0, cancellationToken);
        if (deleted.Count == 0)
            return [];

        _logger.LogDebug("Successfully deleted activity with ID: {Id}", LogText.Sanitize(id));
        // The copies under the id an activity read serves them by (ActivityStateSpanMapper.ToActivity).
        return [id, .. deleted.Skip(1).Select(span => span.OriginalId ?? span.Id).OfType<string>()];
    }

    #endregion
}
