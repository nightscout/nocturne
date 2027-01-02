using System.Text;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Dexcom.Configurations;
using Nocturne.Connectors.Dexcom.Mappers;
using Nocturne.Connectors.Dexcom.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Dexcom.Services;

/// <summary>
///     Connector service for Dexcom Share data source.
/// </summary>
public class DexcomConnectorService
    : TokenConnectorService<DexcomConnectorConfiguration, DexcomAuthTokenProvider>
{
    private readonly DexcomSensorGlucoseMapper _sensorGlucoseMapper;

    public DexcomConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<DexcomConnectorConfiguration> serverResolver,
        ILogger<DexcomConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        DexcomAuthTokenProvider tokenProvider,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _sensorGlucoseMapper = new DexcomSensorGlucoseMapper(logger);
    }

    public override string ServiceName => "Dexcom Share";

    protected override bool RefusesSession(HttpRequestException ex) => ex is DexcomSessionEndedException;

    protected override string AccessRefusedMessage =>
        "Dexcom Share accepted the sign-in but did not accept the new session.";

    /// <summary>
    ///     Fetches SensorGlucose records from the Dexcom Share API; null when the fetch failed.
    /// </summary>
    private async Task<List<SensorGlucose>?> FetchSensorGlucoseAsync(
        DexcomConnectorConfiguration config, TokenSession session, DateTime since, CancellationToken cancellationToken)
    {
        var batchData = await FetchBatchDataAsync(config, session, since, cancellationToken);
        if (batchData == null) return null;

        var records = _sensorGlucoseMapper.MapBatchData(batchData).ToList();
        _logger.LogInformation(
            "[{ConnectorSource}] Retrieved {Count} SensorGlucose records from Dexcom",
            ConnectorSource,
            records.Count
        );
        return records;
    }

    /// <inheritdoc />
    protected override bool NeedsSignIn(SyncRequest request, DexcomConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Contains(SyncDataType.Glucose);

    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, DexcomConnectorConfiguration config) =>
        [ResumeFamily.Glucose];

    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        new Dictionary<string, IReadOnlyCollection<SyncDataType>>
        {
            [DexcomConstants.LookBackStamp] = [SyncDataType.Glucose],
        };

    /// <summary>
    ///     Where this run reads the past readings again from, or <c>null</c> when it does not. The phone fills a gap after
    ///     the signal returns, and a newer reading has by then moved the resume point past it. A gap from before the
    ///     settings named this account stays, since its readings can be another person's.
    /// </summary>
    /// <remarks>
    ///     Recorded before the read, so a look-back that fails does not hold back the next run's new readings.
    /// </remarks>
    private async Task<DateTime?> LookBackFromAsync(
        SyncRequest request, DexcomConnectorConfiguration config, CancellationToken cancellationToken)
    {
        if (!request.Resume.Scheduled)
            return null;

        var now = Clock.GetUtcNow().UtcDateTime;
        var last = await ReadStateBestEffortAsync(
            "read when the past readings were last read again; reading them again", (DateTime?)null,
            () => ResumeStampAsync(DexcomConstants.LookBackStamp, cancellationToken), cancellationToken);
        if (!FullWalkSchedule.IsDue(last, DexcomConstants.LookBackInterval, now))
            return null;

        await WriteStateBestEffortAsync(
            "record the look-back",
            () => SetResumeStampAsync(DexcomConstants.LookBackStamp, now, cancellationToken), cancellationToken);
        return await AccountSinceAsync(config.Username.ToLowerInvariant(), cancellationToken) is { } accountSince
            ? TimeBounds.Later(now - DexcomConstants.LookBack, accountSince)
            : null;
    }

    /// <summary>
    ///     Performs sync, publishing SensorGlucose records directly to the V4 data store.
    /// </summary>
    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        DexcomConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };

        var activeTypes = ResolveActiveTypes(request, config);
        if (!activeTypes.Contains(SyncDataType.Glucose))
        {
            return result;
        }

        try
        {
            var since = ConcreteGaplessWindowStart(request, ResumeFamily.Glucose);
            var readFrom = TimeBounds.Earlier(since, await LookBackFromAsync(request, config, cancellationToken));
            var sensorGlucose = await FetchSensorGlucoseAsync(config, session, readFrom, cancellationToken);

            if (sensorGlucose == null)
            {
                RecordFetchFailure(result, SyncDataType.Glucose, activeTypes);
                return result;
            }

            var late = readFrom < since ? sensorGlucose.FindAll(reading => reading.Timestamp < since) : [];
            await PublishRecordTypeAsync(result, activeTypes,
                sensorGlucose.Except(late).ToList(), config, cancellationToken);
            await PublishLateGlucoseAsync(
                result, activeTypes, [late], DexcomConstants.SameReadingWindow, config, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            RecordSyncError(result, ex);
        }

        return result;
    }

    private async Task<DexcomEntry[]?> FetchBatchDataAsync(
        DexcomConnectorConfiguration config, TokenSession session, DateTime since, CancellationToken cancellationToken)
    {
        var fetched = await ExecuteWithRetryAsync(
            async () => await FetchRawDataCoreAsync(config, session.Token, since, cancellationToken),
            session.ReauthenticateAsync,
            maxRetries: config.MaxRetryAttempts,
            operationName: "FetchDexcomData",
            cancellationToken: cancellationToken
        );

        if (fetched == null) return null;
        var result = ConnectorFaults.NonNullRecords(fetched, _logger, ConnectorSource, "Dexcom entry").ToArray();
        var validEntries = result.Where(e => e.Value > 0).ToArray();
        var minDate = validEntries.Length > 0 ? validEntries.Min(e => e.Wt) : "N/A";
        var maxDate = validEntries.Length > 0 ? validEntries.Max(e => e.Wt) : "N/A";

        _logger.LogInformation(
            "[{ConnectorSource}] Fetched Dexcom batch data: TotalEntries={TotalCount}, ValidEntries={ValidCount}, DateRange={MinDate} to {MaxDate}",
            ConnectorSource,
            result.Length,
            validEntries.Length,
            minDate,
            maxDate
        );

        return result;
    }

    private async Task<DexcomEntry[]?> FetchRawDataCoreAsync(
        DexcomConnectorConfiguration config, string sessionId, DateTime since, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var timeDiff = now - since;
        var maxCount = Math.Ceiling(timeDiff.TotalMinutes / 5);
        var minutes = (int)(maxCount * 5);

        var path =
            $"/ShareWebServices/Services/Publisher/ReadPublisherLatestGlucoseValues?sessionID={sessionId}&minutes={minutes}&maxCount={(int)maxCount}";

        var response = await _httpClient.PostAsync(
            _serverResolver.BuildUrl(config, path),
            new StringContent("{}", Encoding.UTF8, "application/json"),
            cancellationToken
        );

        if (!response.IsSuccessStatusCode
            && DexcomAuthTokenProvider.ReadJsonString(
                await response.Content.ReadAsStringAsync(cancellationToken), DexcomConstants.ErrorCodeProperty) is { } code
            && DexcomConstants.EndedSessionCodes.Contains(code))
            throw new DexcomSessionEndedException(code, response.StatusCode);

        await response.EnsureSuccessWithBodyAsync(cancellationToken);

        var dexcomEntries = await DeserializeResponseAsync<DexcomEntry[]>(response, cancellationToken);
        return dexcomEntries ?? [];
    }
}
