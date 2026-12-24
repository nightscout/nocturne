using System.Net;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Mappers;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tidepool.Services;

/// <summary>
///     Connector service for Tidepool data source.
///     Fetches glucose readings and bolus/food entries, writing V4 models directly.
/// </summary>
public class TidepoolConnectorService
    : TokenConnectorService<TidepoolConnectorConfiguration, TidepoolAuthTokenProvider>
{
    private readonly TidepoolSensorGlucoseMapper _sensorGlucoseMapper;
    private readonly TidepoolV4TreatmentMapper _v4TreatmentMapper;

    public TidepoolConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<TidepoolConnectorConfiguration> serverResolver,
        ILogger<TidepoolConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        TidepoolAuthTokenProvider tokenProvider,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _sensorGlucoseMapper = new TidepoolSensorGlucoseMapper(logger, ConnectorSource);
        _v4TreatmentMapper = new TidepoolV4TreatmentMapper(logger, ConnectorSource);
    }

    public override string ServiceName => "Tidepool";

    /// <summary>
    ///     Tidepool's data endpoint answers a session it no longer honours with 403
    ///     <c>data_cant_view</c>, as it answers a user id the session may not read; it never sends 401.
    /// </summary>
    protected override bool RefusesSession(HttpRequestException ex) => ex.StatusCode == HttpStatusCode.Forbidden;

    protected override string AccessRefusedMessage =>
        "Tidepool accepted the sign-in but refused access to the data. If the shared user ID setting "
        + "has a value, make sure that this account can see that person's data in Tidepool, or clear the setting.";

    protected override bool NeedsSignIn(SyncRequest request, TidepoolConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Count > 0;

    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TidepoolConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Select(ResumeOf);

    /// <summary>Each type resumes from its own newest record, so none moves past what another has not read.</summary>
    private static ResumeKey ResumeOf(SyncDataType type) =>
        type == SyncDataType.Glucose ? ResumeFamily.Glucose : ResumeKey.Of(type);

    private static readonly SyncDataType[] TreatmentTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake];

    /// <remarks>A reset that re-pulls a type looks back for it again on the next scheduled run.</remarks>
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        TreatmentTypes.Append(SyncDataType.Glucose)
            .SelectMany(type => new[] { TidepoolConstants.LookBackReadStamp(type), TidepoolConstants.LookBackAttemptStamp(type) }
                .Select(stamp => KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(stamp, [type])))
            .Append(KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(
                TidepoolConstants.SensorLookBackReadStamp, [SyncDataType.Glucose]))
            .Append(KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(
                TidepoolConstants.SensorLookBackAttemptStamp, [SyncDataType.Glucose]))
            .ToDictionary();

    private Task<DateTime?> LookBackStampAsync(string stamp, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync(
            "read when the records were last read again; reading them again", (DateTime?)null,
            () => ResumeStampAsync(stamp, cancellationToken), cancellationToken);

    private Task RecordLookBackAsync(IEnumerable<string> stamps, DateTime at, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record the look-back",
            () => SetResumeStampsAsync(stamps.ToDictionary(stamp => stamp, _ => (DateTime?)at), cancellationToken),
            cancellationToken);

    /// <summary>
    ///     Reads the treatments of a scheduled run: each type from its own resume point, then, once per
    ///     <see cref="TidepoolConstants.LookBackInterval"/>, over <see cref="TidepoolConstants.LookBack"/>.
    ///     A pump is often uploaded by hand, days after its doses, and a newer dose from a phone or another
    ///     device has by then moved the resume point past them.
    /// </summary>
    /// <remarks>
    ///     The look-back is a read of its own after the short one, so a look-back that fails holds back no
    ///     new dose. It then waits <see cref="TidepoolConstants.LookBackRetryInterval"/>. Each type keeps its
    ///     own stamps, so one that fails, or was off, says nothing about the other.
    /// </remarks>
    private async Task SyncScheduledTreatmentsAsync(
        TypeSync sync, SyncRequest request, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var starts = new Dictionary<SyncDataType, DateTime?>();
        var due = new List<SyncDataType>();
        var neverRead = false;
        foreach (var type in TreatmentTypes.Where(sync.ActiveTypes.Contains))
        {
            var lastRead = await LookBackStampAsync(TidepoolConstants.LookBackReadStamp(type), cancellationToken);
            starts[type] = TreatmentResumePoint(request, sync.Config, type, lastRead);
            if (!await LookBackIsDueAsync(type, lastRead, now, cancellationToken))
                continue;
            due.Add(type);
            neverRead |= lastRead is null;
        }

        // A type that is off is read only to correlate the other, so it is read over the other's window.
        var bolusFrom = starts.TryGetValue(SyncDataType.Boluses, out var boluses) ? boluses : starts[SyncDataType.CarbIntake];
        var foodFrom = starts.TryGetValue(SyncDataType.CarbIntake, out var foods) ? foods : starts[SyncDataType.Boluses];

        // Before the first look-back of a type it may be owed a long stretch, whose meals are paired only
        // with doses read beside them.
        if (neverRead)
            bolusFrom = foodFrom = TimeBounds.Earlier(bolusFrom, foodFrom);

        if (due.Count > 0)
            await RecordLookBackAsync(due.Select(TidepoolConstants.LookBackAttemptStamp), now, cancellationToken);

        var landed = await SyncTreatmentsAsync(sync, bolusFrom, foodFrom, null, cancellationToken);
        if (due.Count == 0)
            return;

        DateTime? lookBackFrom = now - TidepoolConstants.LookBack;
        var shortFrom = TimeBounds.Later(bolusFrom, foodFrom);
        if (lookBackFrom < shortFrom)
            landed = landed.Intersect(
                await SyncTreatmentsAsync(sync, lookBackFrom, lookBackFrom, shortFrom, cancellationToken)).ToHashSet();

        await RecordLookBackAsync(due.Where(landed.Contains).Select(TidepoolConstants.LookBackReadStamp), now, cancellationToken);
    }

    private async Task<bool> LookBackIsDueAsync(
        SyncDataType type, DateTime? lastRead, DateTime now, CancellationToken cancellationToken) =>
        await LookBackIsDueAsync(
            TidepoolConstants.LookBackAttemptStamp(type), lastRead, TidepoolConstants.LookBackInterval, now, cancellationToken);

    private async Task<bool> LookBackIsDueAsync(
        string attemptStamp, DateTime? lastRead, TimeSpan interval, DateTime now, CancellationToken cancellationToken) =>
        FullWalkSchedule.IsDue(lastRead, interval, now)
        && FullWalkSchedule.IsDue(
            await LookBackStampAsync(attemptStamp, cancellationToken), TidepoolConstants.LookBackRetryInterval, now);

    /// <summary>
    ///     Where <paramref name="type"/> resumes. One with nothing stored has no point of its own, and would
    ///     be read from the first-sync start on every run. All of that was read by the time of its last
    ///     look-back, so it goes on from there.
    /// </summary>
    private DateTime? TreatmentResumePoint(
        SyncRequest request, TidepoolConnectorConfiguration config, SyncDataType type, DateTime? lastRead)
    {
        var point = request.Resume.Point(type);
        return lastRead is { } read && point <= FirstSyncStart(config) ? read - CatchUpOverlap : point;
    }

    /// <summary>Reads the treatments of a range in one window, without the gap <see cref="BaseConnectorService{TConfig}.GaplessWindowStart"/> describes.</summary>
    private async Task SyncTreatmentRangeAsync(
        TypeSync sync, SyncRequest request, CancellationToken cancellationToken)
    {
        var from = request.From;
        if (from is not null)
            foreach (var type in TreatmentTypes.Where(sync.ActiveTypes.Contains))
                from = ResumeFrom(from, TreatmentResumePoint(
                    request, sync.Config, type,
                    await LookBackStampAsync(TidepoolConstants.LookBackReadStamp(type), cancellationToken)));

        await SyncTreatmentsAsync(sync, from, from, request.To, cancellationToken);
    }

    /// <summary>
    ///     Reads the glucose readings of the look-back, as <see cref="SyncScheduledTreatmentsAsync"/> reads the
    ///     treatments: a CGM that reports all the time moves the resume point past the readings of a meter, pump or
    ///     receiver uploaded later. Sensor readings are stored only where none are (<see cref="LateReadings"/>).
    /// </summary>
    private async Task SyncGlucoseLookBackAsync(
        TypeSync sync, SyncRequest request, GlucoseLookBack lookBack, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var lastRead = await LookBackStampAsync(lookBack.ReadStamp, cancellationToken);
        if (!await LookBackIsDueAsync(lookBack.AttemptStamp, lastRead, lookBack.Interval, now, cancellationToken))
            return;

        await RecordLookBackAsync([lookBack.AttemptStamp], now, cancellationToken);

        DateTime? from = now - TidepoolConstants.LookBack;
        var to = WindowStart(request, ResumeFamily.Glucose);
        if (from < to
            && !await SyncGlucoseAsync(sync, lookBack.DataType, from, to, cancellationToken, lookBack.OnlyWhereMissing))
            return;

        await RecordLookBackAsync([lookBack.ReadStamp], now, cancellationToken);
    }

    private sealed record GlucoseLookBack(
        string DataType, TimeSpan Interval, string ReadStamp, string AttemptStamp, bool OnlyWhereMissing);

    private static readonly GlucoseLookBack[] GlucoseLookBacks =
    [
        new(TidepoolConstants.DataTypes.Smbg, TidepoolConstants.LookBackInterval,
            TidepoolConstants.LookBackReadStamp(SyncDataType.Glucose),
            TidepoolConstants.LookBackAttemptStamp(SyncDataType.Glucose), OnlyWhereMissing: false),
        new(TidepoolConstants.DataTypes.Cbg, TidepoolConstants.SensorLookBackInterval,
            TidepoolConstants.SensorLookBackReadStamp, TidepoolConstants.SensorLookBackAttemptStamp, OnlyWhereMissing: true),
    ];

    /// <summary>Reads the glucose readings of <paramref name="dataTypes"/> and publishes them.</summary>
    /// <returns>Whether they were read and saved.</returns>
    private async Task<bool> SyncGlucoseAsync(
        TypeSync sync, string dataTypes, DateTime? from, DateTime? to, CancellationToken cancellationToken,
        bool onlyWhereMissing = false)
    {
        var (result, activeTypes, config, session) = sync;
        var (bgValues, refusal, failure) = await FetchDataAsync<TidepoolBgValue[]>(
            config, session, dataTypes, from, to, cancellationToken);
        if (bgValues is null)
        {
            RecordFetchFailure(result, SyncDataType.Glucose, activeTypes, refusal, failure);
            return false;
        }

        if (onlyWhereMissing)
            return await PublishOlderGlucoseSilentlyAsync(
                result, activeTypes, await MissingReadingsAsync(bgValues, cancellationToken), config, cancellationToken);

        var readings = _sensorGlucoseMapper.MapBgValues(bgValues).ToList();
        return await PublishRecordTypeAsync(result, activeTypes, readings, config, cancellationToken)
               || readings.Count == 0;
    }

    private async Task<List<SensorGlucose>> MissingReadingsAsync(
        TidepoolBgValue[] bgValues, CancellationToken cancellationToken)
    {
        var devices = bgValues.GroupBy(bg => bg?.DeviceId)
            .Select(device => _sensorGlucoseMapper.MapBgValues([.. device]).ToList())
            .Where(readings => readings.Count > 0)
            .ToList();
        if (devices.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return [.. devices.SelectMany(readings => readings)];

        var held = await publisher.Glucose.GetHeldSensorGlucoseTimesAsync(
            ConnectorSource,
            devices.Min(readings => readings[0].Timestamp) - TidepoolConstants.SameReadingWindow,
            devices.Max(readings => readings[^1].Timestamp) + TidepoolConstants.SameReadingWindow,
            cancellationToken);
        return LateReadings.WhereMissing(devices, held, TidepoolConstants.SameReadingWindow);
    }

    /// <summary>What every read of one run works with.</summary>
    private sealed record TypeSync(
        SyncResult Result, HashSet<SyncDataType> ActiveTypes, TidepoolConnectorConfiguration Config, TokenSession Session);

    /// <summary>Reads the boluses and foods of one window each and publishes them.</summary>
    /// <returns>The types that were read and saved.</returns>
    private async Task<HashSet<SyncDataType>> SyncTreatmentsAsync(
        TypeSync sync, DateTime? bolusFrom, DateTime? foodFrom, DateTime? to, CancellationToken cancellationToken)
    {
        var (result, activeTypes, config, session) = sync;
        var bolusTask = FetchDataAsync<TidepoolBolus[]>(config, session, TidepoolConstants.DataTypes.Bolus, bolusFrom, to, cancellationToken);
        var foodTask = FetchDataAsync<TidepoolFood[]>(config, session, TidepoolConstants.DataTypes.Food, foodFrom, to, cancellationToken);
        await Task.WhenAll(bolusTask, foodTask);

        var (boluses, bolusRefusal, bolusFailure) = await bolusTask;
        var (foods, foodRefusal, foodFailure) = await foodTask;

        var (mappedBoluses, mappedCarbs, _) = _v4TreatmentMapper.MapTreatments(boluses, foods);

        // Both fetches are issued whenever either type is active, because the correlation
        // that pairs a carb intake with a bolus needs the boluses even when boluses
        // themselves are not being synced.
        if (boluses is null)
            RecordFetchFailure(result, SyncDataType.Boluses, activeTypes, bolusRefusal, bolusFailure);
        if (foods is null)
            RecordFetchFailure(result, SyncDataType.CarbIntake, activeTypes, foodRefusal, foodFailure);

        // Boluses come from the bolus fetch and carb intakes from the food fetch, so each
        // type is reported only when its own fetch came back.
        var landed = new HashSet<SyncDataType>();
        if (boluses is not null
            && (await PublishRecordTypeAsync(result, activeTypes, mappedBoluses, config, cancellationToken)
                || mappedBoluses.Count == 0))
            landed.Add(SyncDataType.Boluses);
        if (foods is not null
            && (await PublishRecordTypeAsync(result, activeTypes, mappedCarbs, config, cancellationToken)
                || mappedCarbs.Count == 0))
            landed.Add(SyncDataType.CarbIntake);

        return landed;
    }

    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        TidepoolConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };

        var activeTypes = ResolveActiveTypes(request, config);
        if (activeTypes.Count == 0)
            return result;

        var sync = new TypeSync(result, activeTypes, config, session);
        var glucoseLanded = false;

        // CBG and SMBG both map to SensorGlucose.
        if (activeTypes.Contains(SyncDataType.Glucose))
        {
            try
            {
                glucoseLanded = await SyncGlucoseAsync(
                    sync, $"{TidepoolConstants.DataTypes.Cbg},{TidepoolConstants.DataTypes.Smbg}",
                    GaplessWindowStart(request, ResumeFamily.Glucose), request.To, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, "Glucose", ex);
            }
        }

        if (activeTypes.Overlaps(TreatmentTypes))
        {
            try
            {
                await (request.Resume.Scheduled
                    ? SyncScheduledTreatmentsAsync(sync, request, cancellationToken)
                    : SyncTreatmentRangeAsync(sync, request, cancellationToken));
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, "Treatments", ex);
            }
        }

        // After the treatments, so a look-back that is slow or fails holds back no new dose.
        if (glucoseLanded && request.Resume.Scheduled)
        {
            foreach (var lookBack in GlucoseLookBacks)
            {
                try
                {
                    await SyncGlucoseLookBackAsync(sync, request, lookBack, cancellationToken);
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
                {
                    RecordTypeSyncError(result, "Glucose", ex);
                }
            }
        }

        return result;
    }

    /// <summary>
    ///     Fetches typed data from the Tidepool API data endpoint.
    /// </summary>
    /// <returns>
    ///     The deserialized collection, or <c>null</c> when the fetch failed: no user id, an error
    ///     response, or exhausted retries. A caller must not read that as an empty window: a type
    ///     the sync could not check has to go unreported, because the count the tenant's sync card
    ///     renders as "checked, found nothing" is a claim the source was reached. With a null
    ///     collection, the refusal is what to tell the tenant when Tidepool refused a new session too, and
    ///     the failure is why, read as soon as the fetch ends because two run at once and the base keeps only the
    ///     last.
    /// </returns>
    private async Task<(T? Data, string? Refusal, ConnectorSyncReason? Failure)> FetchDataAsync<T>(
        TidepoolConnectorConfiguration config, TokenSession session,
        string dataType, DateTime? startDate, DateTime? endDate, CancellationToken cancellationToken) where T : class
    {
        var cached = await TokenProvider.GetCachedSessionAsync();
        var userId = cached?.Metadata?.GetValueOrDefault("UserId");
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning(
                "[{ConnectorSource}] Cannot fetch data: missing user ID",
                ConnectorSource);
            return (null, null, ConnectorSyncReason.SignInUnavailable);
        }

        try
        {
            var data = await ExecuteWithRetryAsync(
                async () => await FetchDataCoreAsync<T>(config, session.Token, userId, dataType, startDate, endDate, cancellationToken),
                async () =>
                {
                    if (!await session.ReauthenticateAsync()) return false;
                    var refreshedSession = await TokenProvider.GetCachedSessionAsync();
                    userId = refreshedSession?.Metadata?.GetValueOrDefault("UserId");
                    return !string.IsNullOrEmpty(userId);
                },
                maxRetries: config.MaxRetryAttempts,
                operationName: $"FetchTidepoolData({dataType})",
                cancellationToken: cancellationToken
            );
            return (data, null, data is null ? RequestFailure : null);
        }
        catch (SourceRefusedAccessException ex)
        {
            return (null, ex.Message, ConnectorFaults.ReasonOf(ex));
        }
    }

    private async Task<T?> FetchDataCoreAsync<T>(
        TidepoolConnectorConfiguration config,
        string token, string userId, string dataType, DateTime? startDate, DateTime? endDate,
        CancellationToken cancellationToken) where T : class
    {
        var url = $"/data/{userId}?type={dataType}";

        if (startDate.HasValue)
            url += $"&startDate={startDate.Value.ToUniversalTime():o}";
        if (endDate.HasValue)
            url += $"&endDate={endDate.Value.ToUniversalTime():o}";

        url = _serverResolver.BuildUrl(config, url);

        var headers = new Dictionary<string, string>
        {
            [TidepoolConstants.Headers.SessionToken] = token
        };

        var response = await GetWithHeadersAsync(url, headers, cancellationToken);

        await response.EnsureSuccessWithBodyAsync(cancellationToken);

        return await DeserializeResponseAsync<T>(response, cancellationToken);
    }
}
