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
        ResolveActiveTypes(request, config).SelectMany(type => WindowResumesFrom(request, ResumeOf(type)));

    /// <summary>Each type resumes from its own newest record, so none moves past what another has not read.</summary>
    private static ResumeKey ResumeOf(SyncDataType type) =>
        type == SyncDataType.Glucose ? ResumeFamily.Glucose : ResumeKey.Of(type);

    private static readonly SyncDataType[] TreatmentTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake];

    /// <remarks>A reset that re-pulls a treatment type looks back for it again on the next scheduled run.</remarks>
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        TreatmentTypes
            .SelectMany(type => new[] { TidepoolConstants.LookBackReadStamp(type), TidepoolConstants.LookBackAttemptStamp(type) }
                .Select(stamp => KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(stamp, [type])))
            .ToDictionary();

    private Task<DateTime?> LookBackStampAsync(string stamp, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync(
            "read when the treatments were last read again; reading them again", (DateTime?)null,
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
        TreatmentSync sync, SyncRequest request, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var nothingStored = FirstSyncStart(sync.Config);
        var starts = new Dictionary<SyncDataType, DateTime?>();
        var due = new List<SyncDataType>();
        var neverRead = false;
        foreach (var type in TreatmentTypes.Where(sync.ActiveTypes.Contains))
        {
            var lastRead = await LookBackStampAsync(TidepoolConstants.LookBackReadStamp(type), cancellationToken);

            // A type with nothing stored has no resume point, and would be read from the first-sync start on
            // every run. All of that was read by the time of its last look-back, so it goes on from there.
            var start = WindowStart(request, ResumeOf(type));
            starts[type] = lastRead is { } read && start <= nothingStored ? read - CatchUpOverlap : start;

            if (!FullWalkSchedule.IsDue(lastRead, TidepoolConstants.LookBackInterval, now)
                || !FullWalkSchedule.IsDue(
                    await LookBackStampAsync(TidepoolConstants.LookBackAttemptStamp(type), cancellationToken),
                    TidepoolConstants.LookBackRetryInterval, now))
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

    /// <summary>What every treatment read of one run works with.</summary>
    private sealed record TreatmentSync(
        SyncResult Result, HashSet<SyncDataType> ActiveTypes, TidepoolConnectorConfiguration Config, TokenSession Session);

    /// <summary>Reads the boluses and foods of one window each and publishes them.</summary>
    /// <returns>The types that were read and saved.</returns>
    private async Task<HashSet<SyncDataType>> SyncTreatmentsAsync(
        TreatmentSync sync, DateTime? bolusFrom, DateTime? foodFrom, DateTime? to, CancellationToken cancellationToken)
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

        // CBG and SMBG both map to SensorGlucose.
        if (activeTypes.Contains(SyncDataType.Glucose))
        {
            try
            {
                var (bgValues, bgRefusal, bgFailure) = await FetchDataAsync<TidepoolBgValue[]>(
                    config, session,
                    $"{TidepoolConstants.DataTypes.Cbg},{TidepoolConstants.DataTypes.Smbg}",
                    WindowStart(request, ResumeFamily.Glucose), request.To, cancellationToken);

                if (bgValues is null)
                {
                    RecordFetchFailure(result, SyncDataType.Glucose, activeTypes, bgRefusal, bgFailure);
                }
                else
                {
                    await PublishRecordTypeAsync(result, activeTypes,
                        _sensorGlucoseMapper.MapBgValues(bgValues).ToList(), config, cancellationToken);
                }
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
                var treatments = new TreatmentSync(result, activeTypes, config, session);
                if (request.Resume.Scheduled)
                    await SyncScheduledTreatmentsAsync(treatments, request, cancellationToken);
                else
                    await SyncTreatmentsAsync(treatments, request.From, request.From, request.To, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, "Treatments", ex);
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
