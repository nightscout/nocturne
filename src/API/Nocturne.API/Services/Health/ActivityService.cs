using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.API.Authorization;
using Nocturne.API.Helpers;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Uploads;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.Health;

/// <summary>
/// Domain service implementation for <see cref="Activity"/> operations with WebSocket broadcasting.
/// Regular activities are stored as <see cref="StateSpan"/> records via <see cref="IStateSpanService"/>.
/// Sleep-typed activities are stored as <see cref="SleepSession"/> records via <see cref="ISleepService"/>.
/// Heart rate and step count sensor data is routed to dedicated tables via <see cref="IActivityDecomposer"/>.
/// On create, all sources are merged, sorted by <see cref="Activity.Mills"/> descending, and re-paginated.
/// </summary>
/// <seealso cref="IActivityService"/>
/// <seealso cref="IStateSpanService"/>
/// <seealso cref="IActivityDecomposer"/>
/// <seealso cref="IHeartRateService"/>
/// <seealso cref="IStepCountService"/>
/// <seealso cref="ISignalRBroadcastService"/>
internal class ActivityService : IActivityService
{
    private readonly IStateSpanService _stateSpanService;
    private readonly ISleepService _sleepService;
    private readonly IDocumentProcessingService _documentProcessingService;
    private readonly ISignalRBroadcastService _signalRBroadcastService;
    private readonly IDataEventSink<Activity> _events;
    private readonly IActivityDecomposer _activityDecomposer;
    private readonly IHeartRateService _heartRateService;
    private readonly IStepCountService _stepCountService;
    private readonly ILogger<ActivityService> _logger;
    private readonly IRejectedUploadRecorder? _rejected;
    private readonly ServedDocuments? _served;

    /// <summary>
    /// Upper bound on rows pulled from each source when reads merge the four sources in memory and
    /// re-paginate, which defeats limit pushdown. Independent of any controller-level ceiling on
    /// what a caller may request.
    /// </summary>
    private const int MaxOverFetch = 100_000;

    /// <summary>
    /// Rows read from each source when a field filter is evaluated in memory after the fetch.
    /// </summary>
    private const int MaxFilteredFetch = 10_000;

    /// <summary>The records of one source a page of a count reads.</summary>
    internal int CountPageSize { get; set; } = FindFilteredFetch.CountPageSize;

    /// <summary>
    /// Every source <see cref="CountActivitiesByCategoryAsync"/> knows how to count, named by the
    /// read scope its records carry.
    /// </summary>
    private static readonly IReadOnlySet<string> CountableCategories = new HashSet<string>(
        StringComparer.Ordinal)
    {
        Scope.TreatmentsRead,
        Scope.HeartRateRead,
        Scope.StepCountRead,
        Scope.SleepRead,
    };

    /// <summary>
    /// Initializes a new instance of <see cref="ActivityService"/>.
    /// </summary>
    public ActivityService(
        IStateSpanService stateSpanService,
        ISleepService sleepService,
        IDocumentProcessingService documentProcessingService,
        ISignalRBroadcastService signalRBroadcastService,
        IDataEventSink<Activity> events,
        IActivityDecomposer activityDecomposer,
        IHeartRateService heartRateService,
        IStepCountService stepCountService,
        ILogger<ActivityService> logger,
        IRejectedUploadRecorder? rejected = null,
        ServedDocuments? served = null
    )
    {
        _stateSpanService =
            stateSpanService ?? throw new ArgumentNullException(nameof(stateSpanService));
        _sleepService =
            sleepService ?? throw new ArgumentNullException(nameof(sleepService));
        _documentProcessingService =
            documentProcessingService
            ?? throw new ArgumentNullException(nameof(documentProcessingService));
        _signalRBroadcastService =
            signalRBroadcastService
            ?? throw new ArgumentNullException(nameof(signalRBroadcastService));
        _events =
            events ?? throw new ArgumentNullException(nameof(events));
        _activityDecomposer =
            activityDecomposer ?? throw new ArgumentNullException(nameof(activityDecomposer));
        _heartRateService =
            heartRateService ?? throw new ArgumentNullException(nameof(heartRateService));
        _stepCountService =
            stepCountService ?? throw new ArgumentNullException(nameof(stepCountService));
        _rejected = rejected;
        _served = served;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public Task<IEnumerable<Activity>> GetActivitiesAsync(
        IReadOnlySet<string> categories,
        string? find = null,
        int? count = null,
        int? skip = null,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    ) => ReadPageAsync(categories, find, count, skip, from, to, oldestFirst: false, everySource: true, cancellationToken);

    /// <inheritdoc />
    public Task<IEnumerable<Activity>> GetShownActivitiesAsync(
        IReadOnlySet<string> categories, int count, int skip, DateTime? from, DateTime? to,
        CancellationToken cancellationToken = default) =>
        ReadPageAsync(categories, find: null, count, skip, from, to, oldestFirst: false, everySource: false, cancellationToken);

    /// <inheritdoc />
    public Task<IEnumerable<Activity>> GetOldestActivitiesAsync(
        IReadOnlySet<string> categories, string? find, int count, int skip, CancellationToken cancellationToken = default) =>
        ReadPageAsync(categories, find, count, skip, from: null, to: null, oldestFirst: true, everySource: true, cancellationToken);

    private async Task<IEnumerable<Activity>> ReadPageAsync(
        IReadOnlySet<string> categories,
        string? find,
        int? count,
        int? skip,
        DateTime? from,
        DateTime? to,
        bool oldestFirst,
        bool everySource,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var actualCount = count ?? 10;
            var actualSkip = skip ?? 0;

            _logger.LogDebug(
                "Getting activity records with find: {Find}, count: {Count}, skip: {Skip}",
                LogText.Sanitize(find),
                actualCount,
                actualSkip
            );

            var query = FindQuery.Parse(find);
            if (!TryWindow(query, ref from, ref to))
                return [];

            // Over-fetch from each source so we can merge and re-paginate. Clamped into range: a
            // large skip overflows the sum, and a non-positive fetch count faults every source
            // query. Callers with no ceiling of their own rely on the upper bound here. A residual
            // field filter runs after the fetch, so the page cannot be pushed down either.
            var fetchCount = query.HasFieldFilters || oldestFirst
                ? MaxFilteredFetch
                : (int)Math.Clamp((long)actualCount + actualSkip, 1, MaxOverFetch);

            var stateSpanActivities = await _stateSpanService.GetActivitiesAsync(
                count: fetchCount,
                skip: 0,
                from: from,
                to: to,
                cancellationToken: cancellationToken
            );

            var heartRates = await ReadHeartRatesAsync(fetchCount, from, to, everySource, cancellationToken);
            var heartRateActivities = heartRates.Select(ActivityDecomposer.HeartRateToActivity);

            var stepCounts = await ReadStepCountsAsync(fetchCount, from, to, everySource, cancellationToken);
            var stepCountActivities = stepCounts.Select(ActivityDecomposer.StepCountToActivity);

            var sleepSessions = await _sleepService.GetSessionsAsync(
                from: from,
                to: to,
                limit: fetchCount,
                offset: 0,
                descending: true,
                cancellationToken: cancellationToken
            );
            if (oldestFirst
                && (stateSpanActivities.Count() >= fetchCount || heartRates.Count() >= fetchCount
                    || stepCounts.Count() >= fetchCount || sleepSessions.Count() >= fetchCount))
                throw new InputRefusedException(
                    $"An ascending sort reads at most {fetchCount} records of each kind. Name a shorter time range in find[created_at].");

            // The sleep read bounds by overlap; every other source bounds by start, as the find does.
            var sleepActivities = sleepSessions
                .Select(ActivityStateSpanMapper.SleepSessionToActivity)
                .Where(a => StartsWithin(a, from, to));

            var matching = Matching(stateSpanActivities, query, cancellationToken)
                .Concat(Matching(heartRateActivities, OfHealthSamples(query), cancellationToken))
                .Concat(Matching(stepCountActivities, OfHealthSamples(query), cancellationToken))
                .Concat(Matching(sleepActivities, query, cancellationToken))
                .Where(a => categories.Contains(ActivityDecomposer.ReadScopeOf(a)));
            var merged = (oldestFirst ? matching.OrderBy(a => a.Mills) : matching.OrderByDescending(a => a.Mills))
                .Skip(actualSkip)
                .Take(actualCount)
                .ToList();

            return merged;
        }
        catch (Exception ex) when (ex is not InputRefusedException)
        {
            _logger.LogError(ex, "Error getting activity records");
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<DateTime?> GetLatestTimestampAsync(
        string source,
        DateTime notAfter,
        CancellationToken cancellationToken = default
    )
    {
        // Max over DateTime? skips the destinations this source has never written to, and is null
        // when that is all of them.
        var candidates = new[]
        {
            await _stateSpanService.GetLatestActivityTimestampAsync(source, notAfter, cancellationToken),
            await _heartRateService.GetLatestTimestampAsync(source, notAfter, cancellationToken),
            await _stepCountService.GetLatestTimestampAsync(source, notAfter, cancellationToken),
        };

        return candidates.Max();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Activity>> GetStoredActivitiesAsync(
        string id,
        CancellationToken cancellationToken = default
    )
    {
        return (await ResolveStoredAsync(id, cancellationToken)).Select(s => s.Record).ToList();
    }

    /// <summary>
    /// The records <see cref="GetStoredActivitiesAsync"/> returns, with the storage each came from.
    /// Each storage is looked up the way its own update and delete find a row: a state span by
    /// client id then primary key, a sleep session by primary key or by the (Source, OriginalId)
    /// key <see cref="ActivityStateSpanMapper.ToSleepSession"/> writes, and a heart rate or step
    /// count by primary key for a Guid and by client id otherwise.
    /// </summary>
    private async Task<List<(ActivityDestination Storage, Activity Record)>> ResolveStoredAsync(
        string id,
        CancellationToken cancellationToken
    )
    {
        try
        {
            _logger.LogDebug("Resolving stored activity records for ID: {Id}", LogText.Sanitize(id));
            var stored = new List<(ActivityDestination Storage, Activity Record)>();

            if (await _stateSpanService.GetActivityByIdAsync(id, cancellationToken) is { } stateSpan)
                stored.Add((ActivityDestination.StateSpan, stateSpan));

            var byKey = Guid.TryParse(id, out var sessionId)
                ? await _sleepService.GetSessionByIdAsync(sessionId, cancellationToken)
                : null;
            var byRecord = await _sleepService.GetSessionBySourceRecordAsync(
                ActivityRouting.SleepSessionSource, id, cancellationToken);
            foreach (var session in new[] { byKey, byRecord }.OfType<SleepSession>().DistinctBy(s => s.Id))
                stored.Add((ActivityDestination.SleepSession, ActivityStateSpanMapper.SleepSessionToActivity(session)));

            if (await _heartRateService.GetHeartRateByIdAsync(id, cancellationToken) is { } heartRate)
                stored.Add((ActivityDestination.HeartRate, ActivityDecomposer.HeartRateToActivity(heartRate)));

            if (await _stepCountService.GetStepCountByIdAsync(id, cancellationToken) is { } stepCount)
                stored.Add((ActivityDestination.StepCount, ActivityDecomposer.StepCountToActivity(stepCount)));

            return stored;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting activity record by ID: {Id}", LogText.Sanitize(id));
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<BulkWrite<Activity>> CreateActivitiesAsync(
        IEnumerable<Activity> activities,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var processedList = PrepareForStorage(activities);
            (processedList, var refused) = UnstorableText.Split(processedList, UnstorableText.ReasonFor);
            await UnstorableText.RecordAsync(refused, UnstorableText.Of, _rejected);
            _logger.LogDebug("Creating {Count} activity records", processedList.Count);

            var copies = await _activityDecomposer.PointAtStoredAsync(processedList, cancellationToken);
            var echoes = processedList.Where(a => copies.GetValueOrDefault(a) == PulledCopy.Echo).ToList();
            var upstreamEdits = processedList.Where(a => copies.GetValueOrDefault(a) == PulledCopy.UpstreamEdit).ToList();

            var regularActivities = new List<Activity>();
            var sensorDataActivities = new List<Activity>();
            var sleepActivities = new List<Activity>();

            foreach (var activity in processedList.Except(echoes, ReferenceEqualityComparer.Instance).Cast<Activity>())
            {
                switch (_activityDecomposer.Classify(activity))
                {
                    case ActivityDestination.HeartRate or ActivityDestination.StepCount:
                        sensorDataActivities.Add(activity);
                        break;
                    case ActivityDestination.SleepSession:
                        sleepActivities.Add(activity);
                        break;
                    default:
                        regularActivities.Add(activity);
                        break;
                }
            }

            var results = new List<Activity>(echoes);

            // Only a user tombstone is skipped here. Any other failure of the sensor and sleep writes
            // reaches the outer handler, which logs and rethrows it, so the uploader gets an error and
            // does not advance its sync marker past a record never stored. A re-send that changed
            // nothing is answered as stored but not announced. A sleep activity is answered and
            // announced as the session it was stored as. Its store does not say whether it was new, so
            // it is announced as an update, which a sink answers by looking for the copy it holds.
            var created = new List<Activity>();
            var updated = new List<Activity>();
            var refusedAMove = false;
            if (sensorDataActivities.Count + sleepActivities.Count > 0)
            {
                // Sensor activities come first, so their indexes in the batch are their own.
                List<Activity> batch = [.. sensorDataActivities, .. sleepActivities];
                var decomposed = await _activityDecomposer.DecomposeBatchAsync(
                    batch, origin, cancellationToken);
                NameAsStored(sensorDataActivities, decomposed);
                refusedAMove = decomposed.RefusedAMove;
                var wrote = decomposed.Wrote;
                var sleepGroups = decomposed.Groups.Skip(sensorDataActivities.Count).ToHashSet();
                var storedSleep = decomposed.CreatedRecords
                    .Where(r => decomposed.GroupOf(r) is { } group && sleepGroups.Contains(group))
                    .Cast<Activity>()
                    .ToList();
                results.AddRange(sensorDataActivities.Where((_, index) => !decomposed.IsLeftOut(index)));
                results.AddRange(storedSleep);
                var inserted = decomposed.CreatedRecords.Select(decomposed.GroupOf).OfType<Guid>().ToHashSet();
                created.AddRange(sensorDataActivities.Where((_, index) => inserted.Contains(decomposed.Groups[index])));
                updated.AddRange(sensorDataActivities.Where((_, index) => wrote[index] && !inserted.Contains(decomposed.Groups[index])));
                if (origin == WriteOrigin.Live)
                    updated.AddRange(await AsStoredAsync(storedSleep, _ => true));
            }

            // Process regular activities through existing StateSpan path
            if (regularActivities.Count > 0)
            {
                var stored = await _stateSpanService.CreateActivitiesAsync(
                    regularActivities,
                    origin,
                    cancellationToken
                );
                results.AddRange(stored);
                refusedAMove |= stored.Rejected.Count > 0;
                created.AddRange(stored.Created);
                if (origin == WriteOrigin.Live)
                    updated.AddRange(await AsStoredAsync(stored.Updated, LeavesOutItsLength));
                await UnstorableText.RecordAsync(
                    [.. stored.SpansKept.Select(kept => new BulkWriteRejection<Activity>(
                        kept.Position, kept.Record, StateSpanWriteScopeGuard.KeptReason(kept.Stored)))],
                    UnstorableText.Of, _rejected);
            }

            // An activity the history clamp refuses is left out of the answer, so what was stored beside it
            // is still announced. A write that stored nothing answers the refusal.
            if (refusedAMove && results.Count == 0)
                throw new HistoryClampRefusalException();

            await _activityDecomposer.RecordAppliedAsync(upstreamEdits, cancellationToken);

            List<Activity> announced = [.. created, .. updated];
            if (origin == WriteOrigin.Live && announced.Count > 0)
            {
                await AnnounceAsync(announced, [], () => BroadcastCreatedAsync(announced));

                if (created.Count > 0)
                    await _events.OnCreatedAsync(created, cancellationToken);
                foreach (var activity in updated)
                    await _events.OnUpdatedAsync(activity, cancellationToken);
            }

            _logger.LogDebug(
                "Successfully created {Count} activity records ({SensorCount} sensor, {SleepCount} sleep, {RegularCount} regular)",
                results.Count,
                sensorDataActivities.Count,
                sleepActivities.Count,
                regularActivities.Count
            );
            return new BulkWrite<Activity>(results, 0) { Rejected = refused };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating activity records");
            throw;
        }
    }

    /// <summary>
    /// Gives each of <paramref name="activities"/> the id its record is served by, which is another where it was
    /// uploaded with none or with one that is no ObjectId, so it is answered, announced and written upstream under
    /// it: a copy upstream holds under any other could be neither told from another app's nor deleted with the record.
    /// </summary>
    private static void NameAsStored(IReadOnlyList<Activity> activities, ActivityDecomposition decomposed)
    {
        var ids = new Dictionary<Guid, string?>();
        foreach (var record in decomposed.StoredRecords)
        {
            if (decomposed.GroupOf(record) is { } group)
                ids[group] = record switch { HeartRate heartRate => heartRate.Id, StepCount stepCount => stepCount.Id, _ => null };
        }

        for (var i = 0; i < activities.Count; i++)
        {
            if (ids.GetValueOrDefault(decomposed.Groups[i]) is { } id)
                activities[i].Id = id;
        }
    }

    /// <inheritdoc />
    public async Task<Activity?> UpdateActivityAsync(
        string id,
        Activity activity,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            _logger.LogDebug("Updating activity record with ID: {Id}", LogText.Sanitize(id));

            activity = PrepareForStorage([activity]).Single();
            await UnstorableText.RefuseEditAsync(activity, UnstorableText.ReasonFor, UnstorableText.Of, _rejected);

            // Try sleep sessions first: GET projects sleep activities with the session Guid as id
            if (Guid.TryParse(id, out var sleepGuid))
            {
                var existingSession = await _sleepService.GetSessionByIdAsync(sleepGuid, cancellationToken);
                if (existingSession != null)
                {
                    var session = ActivityStateSpanMapper.ToSleepSession(activity);

                    var updatedSession = await _sleepService.UpdateSessionAsync(
                        sleepGuid,
                        session,
                        cancellationToken
                    );
                    if (updatedSession == null)
                        return null;

                    var updatedFromSession = ActivityStateSpanMapper.SleepSessionToActivity(updatedSession);
                    await BroadcastActivityUpdateAsync(updatedFromSession, id, cancellationToken);
                    _logger.LogDebug("Successfully updated sleep session for activity ID: {Id}", LogText.Sanitize(id));
                    return updatedFromSession;
                }
            }

            // Sleep-typed payloads whose id is not a session Guid are upserted by
            // OriginalId, matching the row created by CreateActivitiesAsync. Falling
            // through to the StateSpan path would recategorize the record as Exercise.
            if (_activityDecomposer.Classify(activity) == ActivityDestination.SleepSession)
            {
                if (await _activityDecomposer.IsSleepDeletedByUserAsync(id, cancellationToken))
                    throw new RecreationBlockedException("sleep session", RecreationBlockedException.LegacyIdIdentity(id));

                var sleepSession = ActivityStateSpanMapper.ToSleepSession(activity);
                sleepSession.OriginalId = id;
                // A session Guid that missed the live lookup above may name a tombstone, which the
                // upsert finds only by primary key.
                if (Guid.TryParse(id, out _))
                    sleepSession.Id = id;

                var upsertedSession = await _sleepService.UpsertSessionAsync(sleepSession, cancellationToken);
                var upsertedActivity = ActivityStateSpanMapper.SleepSessionToActivity(upsertedSession);
                await BroadcastActivityUpdateAsync((await AsStoredAsync([upsertedActivity], _ => true)).Single(), id, cancellationToken);
                _logger.LogDebug("Successfully upserted sleep session for activity ID: {Id}", LogText.Sanitize(id));
                return upsertedActivity;
            }

            var updatedActivity = await _stateSpanService.UpdateActivityAsync(
                id,
                activity,
                origin,
                cancellationToken
            );

            if (updatedActivity != null)
            {
                await BroadcastActivityUpdateAsync(updatedActivity, id, cancellationToken);

                _logger.LogDebug("Successfully updated activity record with ID: {Id}", LogText.Sanitize(id));
            }

            return updatedActivity;
        }
        catch (RecreationBlockedException)
        {
            _logger.LogDebug("Refused update of activity {Id}: the user deleted it", LogText.Sanitize(id));
            throw;
        }
        catch (InputRefusedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating activity record with ID: {Id}", LogText.Sanitize(id));
            throw;
        }
    }

    /// <summary>
    /// Sanitises and dates activities the same way for create and update. The client timestamp is
    /// applied first because <see cref="IDocumentProcessingService.ProcessTimestamp"/> would date a
    /// record by whole-second <c>created_at</c>, or by the time of receipt when it is absent.
    /// </summary>
    private List<Activity> PrepareForStorage(IEnumerable<Activity> activities)
    {
        var activityList = activities.ToList();
        foreach (var activity in activityList)
            ActivityDecomposer.ApplyClientTimestamp(activity);

        return _documentProcessingService.ProcessDocuments(activityList).ToList();
    }

    /// <inheritdoc cref="ServedDocuments.AsStoredAsync"/>
    private Task<IReadOnlyList<Activity>> AsStoredAsync(IReadOnlyList<Activity> answered, Func<Activity, bool> leftOut) =>
        _served is null ? Task.FromResult(answered) : _served.AsStoredAsync(answered, leftOut);

    private static bool LeavesOutItsLength(Activity activity) =>
        activity.Duration is null && activity.Type != ActivityStateSpanMapper.MotionClassType;

    private Task AnnounceAsync(IReadOnlyList<Activity> written, IReadOnlyList<string> deletedIds, Func<Task> send) =>
        _served is null
            ? send()
            : _served.AnnounceAsync(
                typeof(Activity),
                written,
                deletedIds.Select(id => (id, (object?)null)),
                send,
                new DocumentSends(
                    activity => BroadcastCreatedAsync([(Activity)activity]),
                    activity => BroadcastUpdatedAsync((Activity)activity, ((Activity)activity).Id!),
                    (id, _) => BroadcastDeletedAsync(id)));

    private Task BroadcastCreatedAsync(IReadOnlyList<Activity> activities) =>
        _signalRBroadcastService.BroadcastStorageCreateAsync(
            "activity", new { collection = "activity", data = activities, count = activities.Count });

    private Task BroadcastUpdatedAsync(Activity activity, string id) =>
        _signalRBroadcastService.BroadcastStorageUpdateAsync(
            "activity", new { collection = "activity", data = activity, id });

    private Task BroadcastDeletedAsync(string id) =>
        _signalRBroadcastService.BroadcastStorageDeleteAsync("activity", new StorageDeleteEvent("activity", id));

    /// <summary>
    /// Broadcasts a storage update over SignalR and raises the updated data event.
    /// </summary>
    private async Task BroadcastActivityUpdateAsync(
        Activity updatedActivity,
        string id,
        CancellationToken cancellationToken
    )
    {
        await AnnounceAsync([updatedActivity], [], () => BroadcastUpdatedAsync(updatedActivity, id));

        await _events.OnUpdatedAsync(updatedActivity, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteActivityAsync(
        string id,
        WriteOrigin origin,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            _logger.LogDebug("Deleting activity record with ID: {Id}", LogText.Sanitize(id));

            var deletedIds = new List<string>();
            try
            {
                foreach (var (storage, record) in await ResolveStoredAsync(id, cancellationToken))
                {
                    switch (storage)
                    {
                        case ActivityDestination.StateSpan:
                            deletedIds.AddRange(await _stateSpanService.DeleteActivityAsync(id, origin, cancellationToken));
                            break;
                        case ActivityDestination.SleepSession:
                            if (await _sleepService.DeleteSessionAsync(Guid.Parse(record.Id!), cancellationToken))
                                deletedIds.Add(record.Id!);
                            break;
                        case ActivityDestination.HeartRate:
                            if (await _heartRateService.DeleteHeartRateAsync(id, cancellationToken))
                                deletedIds.Add(id);
                            break;
                        case ActivityDestination.StepCount:
                            if (await _stepCountService.DeleteStepCountAsync(id, cancellationToken))
                                deletedIds.Add(id);
                            break;
                    }
                }
            }
            catch (Exception) when (deletedIds.Count > 0)
            {
                // Each storage commits on its own, so a later storage failing leaves the earlier
                // deletes committed. They are announced anyway, and a broadcast failure here must not
                // replace the storage failure that is rethrown.
                try
                {
                    await AnnounceDeletedAsync(deletedIds);
                }
                catch (Exception broadcastFailure) when (broadcastFailure is not OperationCanceledException)
                {
                    _logger.LogWarning(broadcastFailure, "Could not announce the activity deletes for ID: {Id}", LogText.Sanitize(id));
                }

                throw;
            }

            if (deletedIds.Count > 0)
                await AnnounceDeletedAsync(deletedIds);

            _logger.LogDebug("Deleted {Count} activity records for ID: {Id}", deletedIds.Count, LogText.Sanitize(id));
            return deletedIds.Count > 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting activity record with ID: {Id}", LogText.Sanitize(id));
            throw;
        }
    }

    /// <inheritdoc />
    public async Task AnnounceDeletedAsync(IEnumerable<string> deletedIds)
    {
        List<string> ids = [.. deletedIds.Distinct()];
        await AnnounceAsync([], ids, async () =>
        {
            foreach (var id in ids)
                await BroadcastDeletedAsync(id);
        });

        await _events.OnDeletedAsync(null, CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task<long> CountActivitiesAsync(
        string? find = null,
        CancellationToken cancellationToken = default
    )
    {
        var counts = await CountAsync(CountableCategories, find, from: null, to: null, everySource: true, cancellationToken);
        return counts.Values.Sum();
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, long>> CountActivitiesByCategoryAsync(
        IReadOnlySet<string> categories,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken cancellationToken = default
    ) => CountAsync(categories, find: null, from, to, everySource: false, cancellationToken);

    private Task<IEnumerable<HeartRate>> ReadHeartRatesAsync(
        int count, DateTime? from, DateTime? to, bool everySource, CancellationToken ct) =>
        everySource
            ? _heartRateService.GetStoredHeartRatesAsync(count, 0, from, to, ct)
            : _heartRateService.GetHeartRatesAsync(count, 0, from, to, ct);

    private Task<IEnumerable<StepCount>> ReadStepCountsAsync(
        int count, DateTime? from, DateTime? to, bool everySource, CancellationToken ct) =>
        everySource
            ? _stepCountService.GetStoredStepCountsAsync(count, 0, from, to, ct)
            : _stepCountService.GetStepCountsAsync(count, 0, from, to, ct);

    private async Task<IReadOnlyDictionary<string, long>> CountAsync(
        IReadOnlySet<string> categories,
        string? find,
        DateTime? from,
        DateTime? to,
        bool everySource,
        CancellationToken cancellationToken
    )
    {
        try
        {
            _logger.LogDebug(
                "Counting activity records in {Categories} with find: {Find}",
                string.Join(",", categories),
                LogText.Sanitize(find));

            var query = FindQuery.Parse(find);
            if (!TryWindow(query, ref from, ref to))
                return categories.Where(CountableCategories.Contains).ToDictionary(c => c, _ => 0L, StringComparer.Ordinal);

            // A field filter is matched against the served document, so it reads the records it counts.
            var matches = query.HasFieldFilters;

            // Sequential: the services share one DbContext.
            var counts = new Dictionary<string, long>(StringComparer.Ordinal);
            if (categories.Contains(Scope.TreatmentsRead))
            {
                counts[Scope.TreatmentsRead] = matches
                    ? await CountPagesAsync(
                        async (bound, limit) => await _stateSpanService.GetActivitiesAsync(
                            count: limit, skip: 0, from: from, to: bound, cancellationToken: cancellationToken),
                        query)
                    : await _stateSpanService.CountActivitiesAsync(from, to, cancellationToken);
            }

            if (categories.Contains(Scope.HeartRateRead))
            {
                counts[Scope.HeartRateRead] = matches
                    ? await CountPagesAsync(
                        async (bound, limit) => (await ReadHeartRatesAsync(limit, from, bound, everySource, cancellationToken))
                            .Select(ActivityDecomposer.HeartRateToActivity),
                        OfHealthSamples(query))
                    : await _heartRateService.CountHeartRatesAsync(from, to, everySource, cancellationToken);
            }

            if (categories.Contains(Scope.StepCountRead))
            {
                counts[Scope.StepCountRead] = matches
                    ? await CountPagesAsync(
                        async (bound, limit) => (await ReadStepCountsAsync(limit, from, bound, everySource, cancellationToken))
                            .Select(ActivityDecomposer.StepCountToActivity),
                        OfHealthSamples(query))
                    : await _stepCountService.CountStepCountsAsync(from, to, everySource, cancellationToken);
            }

            if (categories.Contains(Scope.SleepRead))
            {
                counts[Scope.SleepRead] = matches
                    ? await CountPagesAsync(
                        async (bound, limit) => (await _sleepService.GetSessionsAsync(
                                from: from, to: bound, limit: limit, offset: 0, descending: true,
                                cancellationToken: cancellationToken))
                            .Select(ActivityStateSpanMapper.SleepSessionToActivity),
                        query)
                    : await _sleepService.CountSessionsStartingInAsync(from, to, cancellationToken);
            }

            if (query.HasAbandonedRegex)
                _logger.LogWarning("A find $regex ran out of its time budget; the activity count may be too low");

            _logger.LogDebug("Counted {Total} activity records", counts.Values.Sum());
            return counts;

            Task<long> CountPagesAsync(Func<DateTime?, int, Task<IEnumerable<Activity>>> fetchNewest, FindQuery find) =>
                FindFilteredFetch.CountAsync<Activity>(
                    async (bound, limit) => [.. await fetchNewest(bound, limit)],
                    activity => activity.Mills,
                    activity => StartsWithin(activity, from, to) && find.MatchesResidual(activity),
                    to,
                    CountPageSize);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error counting activity records");
            throw;
        }
    }

    /// <summary>
    /// The window a read covers: the find's <c>created_at</c> bounds and the explicit ones, whichever
    /// is narrower on each side. False when no instant falls in it.
    /// </summary>
    private static bool TryWindow(FindQuery query, ref DateTime? from, ref DateTime? to)
    {
        if (!query.TryGetTimeWindow(out var findFrom, out var findTo))
            return false;

        from = TimeBounds.Later(from, findFrom);
        to = TimeBounds.Earlier(to, findTo);
        return true;
    }

    /// <summary>Every activity is bounded by its start, though the sleep read bounds by overlap.</summary>
    private static bool StartsWithin(Activity activity, DateTime? from, DateTime? to) =>
        (from is not { } lower || activity.Mills >= lower.ToMills())
        && (to is not { } upper || activity.Mills <= upper.ToMills());

    private static IEnumerable<Activity> Matching(IEnumerable<Activity> activities, FindQuery query, CancellationToken ct) =>
        query.HasFieldFilters ? activities.Until(ct).Where(a => query.MatchesResidual(a)) : activities;

    /// <summary><paramref name="query"/> as heart rates and step counts match it: they keep a device name cut, where the other activities keep it whole.</summary>
    private static FindQuery OfHealthSamples(FindQuery query) =>
        query.WithStoredDevice(RecordColumnLengths.HealthSampleLabel);
}
