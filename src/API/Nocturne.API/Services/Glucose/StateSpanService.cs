using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Health;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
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
/// <remarks>
/// Every write that touches a <see cref="StateSpanCategory.DataExclusion"/> span clears the cached statistics it
/// changes (<see cref="DataExclusionCacheInvalidation"/>).
/// </remarks>
public class StateSpanService : IStateSpanService
{
    private readonly IStateSpanRepository _repository;
    private readonly DataExclusionCacheInvalidation? _exclusions;
    private readonly ILogger<StateSpanService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="StateSpanService"/>.
    /// </summary>
    /// <param name="repository">The state span repository for data access.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="exclusions">Clears the cached statistics a data exclusion write changes; none in a test without a cache.</param>
    public StateSpanService(
        IStateSpanRepository repository,
        ILogger<StateSpanService> logger,
        DataExclusionCacheInvalidation? exclusions = null)
    {
        _repository = repository;
        _exclusions = exclusions;
        _logger = logger;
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
        _logger.LogDebug("Getting state span by ID: {Id}", id);

        return await _repository.GetStateSpanByIdAsync(id, cancellationToken);
    }

    private Task ClearExclusionCachesAsync(IEnumerable<StateSpan?> spans) =>
        _exclusions?.ClearForAsync(spans) ?? Task.CompletedTask;

    /// <inheritdoc />
    public async Task<StateSpan> UpsertStateSpanAsync(
        StateSpan stateSpan,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Upserting state span with OriginalId: {OriginalId}, Category: {Category}",
            stateSpan.OriginalId, stateSpan.Category);

        var upserted = await _repository.UpsertStateSpanAsync(stateSpan, origin, cancellationToken);
        await ClearExclusionCachesAsync([upserted]);
        return upserted;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpanUpsert>> UpsertStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        if (stateSpans.Count == 0)
            return [];

        var upserted = await _repository.BulkUpsertAsync(stateSpans, origin, cancellationToken);
        await ClearExclusionCachesAsync(upserted.Select(u => u.Span));
        return upserted;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan?>> UpdateStateSpansAsync(
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        var updated = await _repository.UpdateStateSpansAsync(stateSpans, origin, cancellationToken);
        await ClearExclusionCachesAsync(updated);
        return updated;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> RewriteFromUpstreamAsync(
        string source,
        IReadOnlyList<StateSpan> stateSpans,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        var rewritten = await _repository.RewriteFromUpstreamAsync(source, stateSpans, origin, cancellationToken);
        await ClearExclusionCachesAsync(stateSpans);
        return rewritten;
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
    public Task<IReadOnlyList<StateSpan>> GetStateSpansKeyedOrEndingAsync(
        StateSpanCategory category,
        IReadOnlyCollection<string> originalIds,
        IReadOnlyCollection<DateTime> endingAt,
        IReadOnlyCollection<DateTime> firstSuspensionAfter,
        CancellationToken cancellationToken = default)
        => _repository.GetStateSpansKeyedOrEndingAsync(category, originalIds, endingAt, firstSuspensionAfter, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StateSpan>> DeleteStateSpanAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Deleting state span with ID: {Id}", id);

        var deleted = await _repository.DeleteStateSpanAsync(id, origin, cancellationToken);
        await ClearExclusionCachesAsync(deleted);
        return deleted;
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<Guid, DeletedStateSpan>> ResolveDeletedAsync(
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken = default)
        => _repository.ResolveDeletedAsync(ids, cancellationToken);

    /// <inheritdoc />
    public async Task<StateSpan> RestoreStateSpanAsync(
        Guid id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        var restored = await _repository.RestoreAsync(id, origin, cancellationToken);
        await ClearExclusionCachesAsync([restored]);
        return restored;
    }

    /// <inheritdoc />
    public async Task<BulkRestoreResult<StateSpan>> BulkRestoreStateSpansAsync(
        IEnumerable<Guid> ids,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        var result = await _repository.BulkRestoreAsync(ids, origin, cancellationToken);
        await ClearExclusionCachesAsync(result.Restored);
        return result;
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
            id, stateSpan.Category);

        // The span as it was holds the time the move leaves. Read only for an exclusion: the device status fold
        // updates spans of other categories on every upload. A caller moving a span out of the category clears it.
        var before = stateSpan.Category == StateSpanCategory.DataExclusion
            ? await _repository.GetStateSpanByIdAsync(id, cancellationToken)
            : null;
        var updated = await _repository.UpdateStateSpanAsync(id, stateSpan, origin, cancellationToken);
        await ClearExclusionCachesAsync([before, updated]);
        return updated;
    }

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
    public async Task<Activity?> GetActivityByIdAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Getting activity by ID: {Id}", id);

        var stateSpan = await _repository.GetActivityStateSpanByIdAsync(id, cancellationToken);

        if (stateSpan == null)
            return null;

        return ActivityStateSpanMapper.ToActivity(stateSpan);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Activity>> CreateActivitiesAsync(
        IEnumerable<Activity> activities,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        var activityList = activities.ToList();
        _logger.LogDebug("Creating {Count} activities", activityList.Count);

        // Convert activities to StateSpans
        var stateSpans = activityList.Select(ActivityStateSpanMapper.ToStateSpan).ToList();

        // Create the StateSpans
        var createdSpans = await _repository.CreateActivitiesAsStateSpansAsync(
            stateSpans,
            origin,
            cancellationToken);

        // Convert back to activities
        var createdActivities = createdSpans
            .Select(ActivityStateSpanMapper.ToActivity)
            .Where(a => a != null)
            .Cast<Activity>()
            .ToList();

        _logger.LogDebug("Successfully created {Count} activities", createdActivities.Count);

        return createdActivities;
    }

    /// <inheritdoc />
    public async Task<Activity?> UpdateActivityAsync(
        string id,
        Activity activity,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Updating activity with ID: {Id}", id);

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

        _logger.LogDebug("Successfully updated activity with ID: {Id}", id);

        return ActivityStateSpanMapper.ToActivity(updatedSpan);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> DeleteActivityAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Deleting activity with ID: {Id}", id);

        var deleted = await _repository.DeleteActivityStateSpanAsync(id, origin, cancellationToken);
        if (deleted.Count == 0)
            return [];

        _logger.LogDebug("Successfully deleted activity with ID: {Id}", id);
        // The copies under the id an activity read serves them by (ActivityStateSpanMapper.ToActivity).
        return [id, .. deleted.Skip(1).Select(span => span.OriginalId ?? span.Id).OfType<string>()];
    }

    #endregion
}
