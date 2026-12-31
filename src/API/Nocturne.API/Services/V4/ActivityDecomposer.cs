using System.Runtime.CompilerServices;
using Nocturne.API.Services.Health;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Decomposes legacy <see cref="Activity"/> records into typed v4 models (<see cref="HeartRate"/>,
/// <see cref="StepCount"/> or <see cref="SleepSession"/>) as <see cref="Classify"/> routes them. Supports idempotent
/// create-or-update by the id a record arrives under.
/// </summary>
/// <seealso cref="IActivityDecomposer"/>
public class ActivityDecomposer : DecomposerBase, IActivityDecomposer
{
    private const string XDripHeartRateType = "hr-bpm";

    private readonly IActivityRecordRepository _records;
    private readonly IStateSpanRepository _stateSpanRepository;
    private readonly ISleepService _sleepService;
    private readonly IDecomposedActivityKeys _keys;
    private readonly IDocumentProcessingService _documents;
    private readonly TimeProvider _time;
    private readonly ConditionalWeakTable<Activity, PlannedIdentity> _upstreamEdits = new();

    /// <param name="records">Writes heart rates and step counts and reads the activity tombstones.</param>
    /// <param name="stateSpanRepository">Repository for bulk-creating regular activities as StateSpans.</param>
    /// <param name="sleepService">Upserts each sleep activity as a sleep session.</param>
    /// <param name="keys">The ids activities are stored under, and what write-back sent of them.</param>
    /// <param name="documents">Gives the type an activity is stored under.</param>
    /// <param name="timeProvider">Dates an activity that carries no time of its own by its receipt.</param>
    /// <param name="logger">Logger instance for this decomposer.</param>
    public ActivityDecomposer(
        IActivityRecordRepository records,
        IStateSpanRepository stateSpanRepository,
        ISleepService sleepService,
        IDecomposedActivityKeys keys,
        IDocumentProcessingService documents,
        TimeProvider timeProvider,
        ILogger<ActivityDecomposer> logger)
        : base(logger)
    {
        _records = records ?? throw new ArgumentNullException(nameof(records));
        _stateSpanRepository = stateSpanRepository;
        _sleepService = sleepService;
        _keys = keys;
        _documents = documents;
        _time = timeProvider;
    }

    /// <summary>
    /// The activity tables as one. Write-back sends an activity under its own id, a span's uuid when its
    /// uploader gave it none, as its <c>identifier</c>, so no other form of it comes back.
    /// </summary>
    private KeyedTable ActivityTable => new(
        async (ids, ct) => (await _keys.GetHeldLegacyIdsAsync(ids, ct)).Held,
        [],
        _keys.FindUnkeyedOwnIdsAsync,
        async (ids, ct) => (await _keys.AdoptOwnIdsAsync(ids, ct)).Select(id => (id, (Guid?)null)),
        (_, _) => Task.FromResult(0),
        _keys.GetLegacyIdsWriteBackMaySendAsync);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Activity, PulledCopy>> ReadPulledCopiesAsync(
        IReadOnlyList<Activity> activities, CancellationToken ct = default)
        => Copies(await PlanAsync(activities, ct));

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Activity, PulledCopy>> PointAtStoredAsync(
        IReadOnlyList<Activity> activities, CancellationToken ct = default)
    {
        var pointed = await ApplyStoredIdentitiesAsync(
            await PlanAsync(activities, ct), [ActivityTable], changed => PlanAsync(changed, ct), ct);
        foreach (var (activity, planned) in pointed.Where(p => p.Value.UpstreamEdit))
        {
            activity.DataSource = planned.Owner;
            _upstreamEdits.AddOrUpdate(activity, planned);
        }
        return Copies(pointed);
    }

    /// <inheritdoc />
    public Task RecordAppliedAsync(IReadOnlyList<Activity> upstreamEdits, CancellationToken ct = default)
        => _keys.RecordAppliedAsync(
            [.. upstreamEdits.SelectMany(a =>
            {
                var applied = new WriteBackSentRecord(
                    a.Id, null, [WriteBackFingerprint.Of(a)],
                    RecordAccepted: _upstreamEdits.TryGetValue(a, out var planned) && planned.RecordAccepted);
                return Guid.TryParse(a.Id, out var rowId)
                    ? new[] { applied, applied with { LegacyId = null, RecordId = rowId } }
                    : [applied];
            })], ct);

    private async Task<Dictionary<Activity, PlannedIdentity>> PlanAsync(IReadOnlyList<Activity> activities, CancellationToken ct)
    {
        if (!ReadFromNightscout)
            return new Dictionary<Activity, PlannedIdentity>(ReferenceEqualityComparer.Instance);

        var now = _time.GetUtcNow();
        return await PlanStoredIdentitiesAsync(
            activities, [ActivityTable], ct,
            sentCopy: (activity, stored) =>
                WriteBackFingerprint.MayBeSent(stored, WriteBackFingerprint.Of(activity), now));
    }

    private static Dictionary<Activity, PulledCopy> Copies(IReadOnlyDictionary<Activity, PlannedIdentity> plans) =>
        new(plans.Select(p => KeyValuePair.Create(p.Key, p.Value.Copy)), ReferenceEqualityComparer.Instance);

    /// <inheritdoc />
    public ActivityDestination Classify(Activity activity) => ActivityRouting.Classify(activity);

    /// <summary>
    /// The <see cref="DecomposerBase.Fingerprint"/> of an upstream activity as the source serves it, its
    /// extension fields in key order.
    /// </summary>
    internal static string UpstreamFingerprint(Activity a) => Fingerprint(
    [
        a.Type, a.CreatedAt, a.Timestamp, a.Mills, a.UtcOffset, a.Description, a.Duration, a.Intensity,
        a.Notes, a.EnteredBy, a.Distance, a.DistanceUnits, a.Energy, a.EnergyUnits, a.Name,
        UploadedCredentials.AsSent(a, a.AdditionalProperties)?.Where(p => !XDripStepKeys.IsRepeated(a, p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new[] { p.Key, p.Value }).ToArray(),
    ]);

    /// <summary>
    /// Precedence is mills, <c>timestamp</c>, <c>timeStamp</c>, <c>created_at</c>, then
    /// <paramref name="receivedAt"/>. xDrip's <c>timeStamp</c> is read from extension data because
    /// binding is case-sensitive, and it ranks above <c>created_at</c>, which xDrip truncates to
    /// whole seconds.
    /// </summary>
    internal static void NormalizeMills(Activity activity, DateTimeOffset receivedAt)
    {
        if (ApplyClientTimestamp(activity))
            return;

        if (ActivityTime.CreatedAt(activity) is { } createdAt)
        {
            activity.Mills = createdAt;
            return;
        }

        // Dated by receipt, like a Nightscout upload with no created_at.
        activity.Mills = receivedAt.ToUnixTimeMilliseconds();
        activity.CreatedAt ??= IsoTimestamp.Format(receivedAt.UtcDateTime);
    }

    /// <summary>
    /// The first three rungs of <see cref="NormalizeMills"/>: mills, <c>timestamp</c>,
    /// <c>timeStamp</c>. Returns whether Mills is set.
    /// </summary>
    internal static bool ApplyClientTimestamp(Activity activity)
    {
        if (activity.Mills > 0)
            return true;

        var mills = ActivityTime.Client(activity);
        if (mills <= 0)
            return false;

        activity.Mills = mills;
        activity.UtcOffset ??= 0;
        return true;
    }

    /// <inheritdoc />
    public string RequiredWriteScope(Activity activity) => WriteScopeOf(Classify(new Activity
    {
        Type = activity.Type is { } type ? _documents.SanitizeHtml(type) : null,
        AdditionalProperties = activity.AdditionalProperties,
    }));

    private static string WriteScopeOf(ActivityDestination destination) => destination switch
    {
        ActivityDestination.HeartRate => Scope.HeartRateReadWrite,
        ActivityDestination.StepCount => Scope.StepCountReadWrite,
        ActivityDestination.SleepSession => Scope.SleepReadWrite,
        _ => Scope.TreatmentsReadWrite,
    };

    /// <summary>
    /// Returns the OAuth read scope required to see this activity. Derived from
    /// <see cref="WriteScopeOf"/> so the read gate and the storage destination cannot drift
    /// apart. A destination with no read counterpart falls back to <see cref="Scope.FullAccess"/>,
    /// which only an admin grant holds.
    /// </summary>
    /// <param name="activity">The activity to classify.</param>
    public string RequiredReadScope(Activity activity)
    {
        return ReadScopeOf(activity);
    }

    /// <inheritdoc cref="RequiredReadScope"/>
    internal static string ReadScopeOf(Activity activity)
    {
        return Scope.ImpliedReadScope(WriteScopeOf(ActivityRouting.Classify(activity))) ?? Scope.FullAccess;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A fixed number of round trips per table whatever the batch's size: the activities are
    /// classified and mapped, heart rates and step counts are written together
    /// (<see cref="IActivityRecordRepository.WriteHealthSeriesAsync"/>), then the regular activities
    /// are written as state spans. Sleep activities are written one by one, each upserted as a
    /// sleep session, and are always reported as created. Written with no connector publish under way,
    /// the rows' upstream fingerprints are cleared (<see cref="DecomposerBase.OpenRestatedScope"/>).
    /// </remarks>
    public async Task<ActivityDecomposition> DecomposeBatchAsync(
        IReadOnlyList<Activity> activities, WriteOrigin origin, CancellationToken ct = default)
    {
        var result = new ActivityDecomposition();
        if (activities.Count == 0)
            return result;

        var groups = activities.Select(_ => Guid.CreateVersion7()).ToList();
        result.Begin(groups);
        result.CorrelationId = groups[0];

        var heartRates = new List<(int Index, HeartRate Model)>();
        var stepCounts = new List<(int Index, StepCount Model)>();
        var sleep = new List<(int Index, Activity Activity)>();
        var regular = new List<Activity>();
        var receivedAt = _time.GetUtcNow();
        for (var i = 0; i < activities.Count; i++)
        {
            var activity = activities[i];
            if (SkipsUndated && ActivityTime.IsUndated(activity))
            {
                result.SkippedUndated++;
                continue;
            }

            NormalizeMills(activity, receivedAt);
            switch (Classify(activity))
            {
                case ActivityDestination.HeartRate:
                    heartRates.Add((i, MapToHeartRate(activity)));
                    break;
                case ActivityDestination.StepCount:
                    stepCounts.Add((i, MapToStepCount(activity)));
                    break;
                case ActivityDestination.SleepSession:
                    sleep.Add((i, activity));
                    break;
                default:
                    regular.Add(activity);
                    break;
            }
        }

        var stateSpans = regular.Select(ActivityStateSpanMapper.ToStateSpan).ToList();
        using var restated = OpenRestatedScope(
        [
            .. heartRates.Select(h => h.Model.Id),
            .. stepCounts.Select(s => s.Model.Id),
            .. sleep.Select(s => s.Activity.Id),
            .. stateSpans.Select(s => s.OriginalId),
        ]);

        var written = await _records.WriteHealthSeriesAsync(heartRates, stepCounts, ct);
        foreach (var index in written.HeartRateWrites.DeletedByUser.Concat(written.StepCountWrites.DeletedByUser))
            result.DeletedByUser(index);
        foreach (var index in written.HeartRateWrites.RefusedMoves.Concat(written.StepCountWrites.RefusedMoves))
            result.RefusedMove(index);
        Report(written.HeartRateWrites, result, groups);
        Report(written.StepCountWrites, result, groups);

        await WriteSleepAsync(sleep, groups, result, ct);

        if (stateSpans.Count > 0)
        {
            var created = await _stateSpanRepository.CreateActivitiesAsStateSpansAsync(stateSpans, origin, ct);
            result.CreatedRecords.AddRange(created.Select(s => ActivityStateSpanMapper.ToActivity(s)!));
        }

        Logger.LogDebug(
            "Batch-decomposed {Count} activities ({HeartRate} HR, {StepCount} steps, {Sleep} sleep, {Regular} regular)",
            activities.Count, heartRates.Count, stepCounts.Count, sleep.Count, regular.Count);

        return result;
    }

    /// <summary>
    /// Upserts each sleep activity as a <see cref="SleepSession"/>. A session the user deleted is
    /// reported through <see cref="ActivityDecomposition.DeletedByUser"/> and does not fail the batch, and neither does one
    /// the history clamp refuses.
    /// A copy read from Nightscout that names a session by its uuid, as write-back sends one no source record names, is
    /// written onto that session.
    /// </summary>
    private async Task WriteSleepAsync(
        List<(int Index, Activity Activity)> sleep, IReadOnlyList<Guid> groups, ActivityDecomposition result,
        CancellationToken ct)
    {
        foreach (var (index, activity) in sleep)
        {
            try
            {
                var session = ActivityStateSpanMapper.ToSleepSession(activity);
                var named = activity.UpstreamIdentifier ?? activity.Id;
                if (ReadFromNightscout && Guid.TryParse(named, out _))
                    session.Id = named;
                var created = ActivityStateSpanMapper.SleepSessionToActivity(await _sleepService.UpsertSessionAsync(session, ct));
                result.RecordOwners[created] = groups[index];
                result.CreatedRecords.Add(created);
            }
            catch (RecreationBlockedException)
            {
                result.DeletedByUser(index);
            }
            catch (HistoryClampRefusalException)
            {
                result.RefusedMove(index);
            }
        }
    }

    /// <summary>Folds a table's committed records into <paramref name="result"/>, each owned by the activity that wrote it.</summary>
    private static void Report<T>(ActivitySeriesWrite<T> written, ActivityDecomposition result, IReadOnlyList<Guid> groups)
        where T : class
    {
        Fold(written.Created, result.CreatedRecords);
        Fold(written.Updated, result.UpdatedRecords);
        Fold(written.Unchanged, result.UnchangedRecords);

        void Fold(IReadOnlyList<(int Index, T Record)> rows, List<object> into)
        {
            foreach (var (index, record) in rows)
            {
                result.RecordOwners[record] = groups[index];
                into.Add(record);
            }
        }
    }

    /// <inheritdoc/>
    public Task<bool> IsDeletedByUserAsync(string id, CancellationToken ct = default) =>
        _records.IsDeletedByUserAsync(id, ct);

    /// <inheritdoc/>
    public Task<bool> IsSleepDeletedByUserAsync(string id, CancellationToken ct = default) =>
        _records.IsSleepDeletedByUserAsync(id, ct);

    /// <inheritdoc/>
    public async Task<int> DeleteByLegacyIdAsync(string legacyId, WriteOrigin origin, CancellationToken ct = default)
    {
        var deleted = await _records.DeleteByLegacyIdAsync(legacyId, ct);
        if (deleted > 0)
            Logger.LogDebug(
                "Deleted {Count} decomposed records for legacy activity {LegacyId}",
                deleted,
                legacyId
            );

        return deleted;
    }

    // --- Reverse mapping for backward-compat GET ---

    /// <summary>
    /// Reconstructs a legacy <see cref="Activity"/> from a stored <see cref="HeartRate"/> record
    /// for backward-compatible GET responses on the v1/v3 activities endpoint.
    /// </summary>
    /// <param name="heartRate">The v4 heart-rate record to reverse-map.</param>
    /// <returns>An <see cref="Activity"/> with <c>bpm</c> and <c>accuracy</c> in its additional properties.</returns>
    internal static Activity HeartRateToActivity(HeartRate heartRate)
    {
        var activity = new Activity
        {
            Id = heartRate.Id,
            Type = heartRate.Type,
            Mills = heartRate.Mills,
            CreatedAt = heartRate.CreatedAt,
            UtcOffset = heartRate.UtcOffset,
            EnteredBy = heartRate.EnteredBy,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["bpm"] = heartRate.Bpm,
                ["accuracy"] = heartRate.Accuracy,
            },
        };

        if (heartRate.Device != null)
            activity.AdditionalProperties["device"] = heartRate.Device;

        return activity;
    }

    /// <summary>
    /// Reconstructs a legacy <see cref="Activity"/> from a stored <see cref="StepCount"/> record
    /// for backward-compatible GET responses on the v1/v3 activities endpoint.
    /// </summary>
    /// <param name="stepCount">The v4 step-count record to reverse-map.</param>
    /// <returns>
    /// An <see cref="Activity"/> with <c>metric</c> and <c>source</c> in its additional properties, and for an
    /// xDrip record the <c>steps</c> and <c>timeStamp</c> it was sent with.
    /// </returns>
    internal static Activity StepCountToActivity(StepCount stepCount)
    {
        var activity = new Activity
        {
            Id = stepCount.Id,
            Type = stepCount.Type,
            Mills = stepCount.Mills,
            CreatedAt = stepCount.CreatedAt,
            UtcOffset = stepCount.UtcOffset,
            EnteredBy = stepCount.EnteredBy,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["metric"] = stepCount.Metric,
                ["source"] = stepCount.Source,
            },
        };

        if (stepCount.Device != null)
            activity.AdditionalProperties["device"] = stepCount.Device;
        if (stepCount.IsPossibleRunningTotal())
        {
            activity.AdditionalProperties[XDripStepKeys.Steps] = stepCount.Metric;
            activity.AdditionalProperties[XDripStepKeys.Time] = stepCount.Mills;
        }

        return activity;
    }

    // --- Mapping helpers ---

    /// <summary>
    /// Maps a heart-rate activity. An xDrip <c>hr-bpm</c> record without an id gets a sync key built
    /// from its time: xDrip keeps one reading per timestamp and resends the newest reading of each
    /// sync cycle, so a resend updates the stored row.
    /// </summary>
    internal static HeartRate MapToHeartRate(Activity activity)
    {
        var props = activity.AdditionalProperties ?? new Dictionary<string, object>();

        var heartRate = new HeartRate
        {
            Id = activity.Id,
            Type = activity.Type,
            Mills = activity.Mills,
            Bpm = GetIntValue(props, "bpm"),
            Accuracy = GetIntValue(props, "accuracy"),
            Device = GetStringValue(props, "device") ?? activity.EnteredBy,
            EnteredBy = activity.EnteredBy,
            CreatedAt = activity.CreatedAt,
            UtcOffset = activity.UtcOffset,
            DataSource = activity.DataSource,
        };

        if (activity.Id is null && activity.Mills > 0
            && string.Equals(activity.Type, XDripHeartRateType, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(heartRate.DataSource))
                heartRate.DataSource = DataSources.XDrip;
            heartRate.SyncIdentifier = $"{XDripHeartRateType}:{activity.Mills}";
        }

        return heartRate;
    }

    /// <summary>
    /// Maps a step-count activity. An xDrip <c>steps-total</c> record gets
    /// <see cref="StepCount.PossibleRunningTotalFlag"/>. Without an id it also gets a sync key built
    /// from its time, which xDrip keeps unique per record and resends when the last record's count
    /// grows, so a resend updates the stored row.
    /// </summary>
    internal static StepCount MapToStepCount(Activity activity)
    {
        var props = activity.AdditionalProperties ?? new Dictionary<string, object>();
        var hasMetric = props.ContainsKey("metric");
        var isXDripSteps = !hasMetric
            && string.Equals(activity.Type, StepCount.XDripStepsTotalType, StringComparison.OrdinalIgnoreCase);

        var stepCount = new StepCount
        {
            Id = activity.Id,
            Type = activity.Type,
            Mills = activity.Mills,
            Metric = hasMetric ? GetIntValue(props, "metric") : GetIntValue(props, "steps"),
            // Source is not provenance: that is DataSource.
            Source = GetIntValue(props, "source") | (isXDripSteps ? StepCount.PossibleRunningTotalFlag : 0),
            Device = GetStringValue(props, "device") ?? activity.EnteredBy,
            EnteredBy = activity.EnteredBy,
            CreatedAt = activity.CreatedAt,
            UtcOffset = activity.UtcOffset,
            DataSource = activity.DataSource,
        };

        if (isXDripSteps && activity.Id is null && activity.Mills > 0)
        {
            if (string.IsNullOrEmpty(stepCount.DataSource))
                stepCount.DataSource = DataSources.XDrip;
            stepCount.SyncIdentifier = $"{StepCount.XDripStepsTotalType}:{activity.Mills}";
        }

        return stepCount;
    }

    private static int GetIntValue(Dictionary<string, object> props, string key) =>
        KeptField.LenientLong(props.GetValueOrDefault(key)) is var l and >= int.MinValue and <= int.MaxValue ? (int)l : 0;

    private static string? GetStringValue(Dictionary<string, object> props, string key) =>
        props.TryGetValue(key, out var value) ? KeptField.LenientString(value) : null;
}
