using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Connectors.Glooko.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Timezones;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Glooko.Services;

/// <summary>
///     Connector service for Glooko data source.
///     Based on the original nightscout-connect Glooko implementation.
/// </summary>
public class GlookoConnectorService
    : TokenConnectorService<GlookoConnectorConfiguration, GlookoAuthTokenProvider>
{
    private readonly IMealMatchLinker? _mealMatchLinker;
    private readonly ITimezoneTimelineService? _timezoneTimelineService;
    private readonly IDeviceClockService? _deviceClockService;
    private readonly ITherapySettingsResolver? _therapySettings;
    private readonly ILogger<GlookoConnectorService> _glookoLogger;
    private readonly TimeSpan _endpointPause;

    // Glooko limits a burst of v2 requests, so each request after the first in a window waits this long.
    private static readonly TimeSpan DefaultEndpointPause = TimeSpan.FromSeconds(5);

    public GlookoConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<GlookoConnectorConfiguration> serverResolver,
        ILogger<GlookoConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        GlookoAuthTokenProvider tokenProvider,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null,
        IMealMatchLinker? mealMatchLinker = null,
        ITimezoneTimelineService? timezoneTimelineService = null,
        IDeviceClockService? deviceClockService = null,
        TimeSpan? endpointPause = null,
        ITherapySettingsResolver? therapySettings = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _mealMatchLinker = mealMatchLinker;
        _timezoneTimelineService = timezoneTimelineService;
        _deviceClockService = deviceClockService;
        _therapySettings = therapySettings;
        _endpointPause = endpointPause ?? DefaultEndpointPause;
        _glookoLogger = logger;
    }

    public override string ServiceName => "Glooko";

    protected override bool Stores(GlookoConnectorConfiguration config, object record) =>
        GlookoModeKinds.Stores(config.ReadState, record);

    /// <remarks>
    ///     What a change of the mode has read again was stored before, so it is no news. The last day goes out live, also when
    ///     the change left no record: the change took it back at Nightscout. Notes share the
    ///     run's origin with the doses, which are stored before them.
    /// </remarks>
    protected override WriteOrigin? OriginOf(GlookoConnectorConfiguration config, object record) =>
        config.ReadState is not { Importing: true } || GlookoModeKinds.TimeOf(record) is not { } at ? null
        : at < Clock.GetUtcNow().UtcDateTime - LiveSpan ? WriteOrigin.Backfill : WriteOrigin.Live;

    private const string SyncSucceededMessage = "Sync completed successfully";

    protected override Task PrepareSignInAsync(
        GlookoConnectorConfiguration config, CancellationToken cancellationToken) =>
        ReportSyncMessageAsync(SyncMessageType.Authenticating, null, cancellationToken);

    private async Task ApplySessionAsync(GlookoSyncContext context, TokenSession session)
    {
        // The token IS the session cookie for Glooko
        context.SessionCookie = session.Token;

        // Retrieve user data from cache metadata via the token provider's public accessor
        var cached = await TokenProvider.GetCachedSessionAsync();
        if (cached?.Metadata != null && cached.Metadata.TryGetValue("UserData", out var userDataJson))
        {
            context.UserData = JsonSerializer.Deserialize<GlookoUserData>(userDataJson);
        }

        if (cached?.Metadata != null
            && cached.Metadata.TryGetValue(GlookoAuthTokenProvider.RegionMetadataKey, out var region))
            context.Region = region;

        TrackSuccessfulRequest();
    }

    /// <summary>
    ///     Validates that the session is active and the Glooko user code is available.
    ///     Throws <see cref="InvalidOperationException"/> if not authenticated.
    ///     Returns null and logs a warning if the user code is missing.
    /// </summary>
    private string? EnsureAuthenticatedAndGetCode(GlookoSyncContext context)
    {
        if (string.IsNullOrEmpty(context.SessionCookie))
            throw new InvalidOperationException(
                "Not authenticated with Glooko. Call AuthenticateAsync first.");

        var code = context.PatientCode;
        if (code == null)
            _logger.LogWarning("Missing Glooko user code, cannot fetch data");

        return code;
    }

    /// <summary>
    ///     Sends a GET request to a Glooko API endpoint with standard headers.
    ///     Relative paths are resolved against the region the session signed in on.
    /// </summary>
    private async Task<JsonElement?> FetchFromGlookoEndpoint(GlookoSyncContext context, string url)
    {
        var baseUrl = GlookoConstants.ResolveBaseUrl(context.ServerRegion);
        var webOrigin = GlookoConstants.ResolveWebOrigin(context.ServerRegion);
        var absoluteUrl = url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? url
            : $"{baseUrl}{url}";

        _logger.LogDebug("GLOOKO FETCHER LOADING {Url}", absoluteUrl);

        var request = new HttpRequestMessage(HttpMethod.Get, absoluteUrl).LimitedWith(GlookoConstants.RateLimitStatus);
        GlookoHttpHelper.ApplyStandardHeaders(request, webOrigin, context.SessionCookie);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, context.CancellationToken);
        }
        catch (OutboundRefusedException ex) when (ex.IsFinal)
        {
            TrackRefusedRequest(ex, "A Glooko request");
            throw;
        }

        if (response.IsSuccessStatusCode)
        {
            var json = await GlookoHttpHelper.ReadResponseAsync(response);

            if (IsHtml(response, json))
            {
                _logger.LogWarning(
                    "Glooko answered {Url} with an HTML page instead of JSON; the session has expired", absoluteUrl);
                throw new GlookoSessionExpiredException(
                    $"Glooko returned an HTML page instead of JSON for {absoluteUrl}");
            }

            _logger.LogDebug("[{ConnectorSource}] Response {StatusCode} from {Url}: {Json}",
                ConnectorSource, (int)response.StatusCode, absoluteUrl, json);
            return JsonSerializer.Deserialize<JsonElement>(json);
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning("Unauthorized (401) fetching from {Url}; the session has expired", absoluteUrl);
            throw new GlookoSessionExpiredException($"Glooko returned 401 Unauthorized for {absoluteUrl}");
        }

        if (response.StatusCode == GlookoConstants.RateLimitStatus)
        {
            _logger.LogWarning("Rate limited (422) fetching from {Url}", absoluteUrl);
            throw new SourceFetchException("422 UnprocessableEntity - Rate limited", new(ConnectorSyncReason.RateLimited, (int)response.StatusCode));
        }

        // 403 on a patient-scoped endpoint (e.g. {"code":"data_cant_view"}) means the cached
        // glookoCode is no longer authorized — typically it changed after an account/data-source
        // re-link. Surface a distinct type so the sync re-authenticates and re-resolves the code
        // instead of hammering the stale one until the 24h session cache expires.
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            var body = await GlookoHttpHelper.ReadResponseAsync(response);
            _logger.LogWarning("Forbidden (403) fetching from {Url}: {Body}", absoluteUrl, body);
            throw new GlookoDataForbiddenException($"Glooko returned 403 Forbidden for {absoluteUrl}: {body}");
        }

        _logger.LogWarning("Failed to fetch from {Url}: {StatusCode}", absoluteUrl, response.StatusCode);
        throw new HttpRequestException(
            $"HTTP {(int)response.StatusCode} {response.StatusCode}", inner: null, response.StatusCode);
    }

    /// <summary>
    ///     Whether a successful response is a web page rather than API data. Glooko serves an expired
    ///     session a redirect to its sign-in page, which the outbound handler follows to a 200.
    /// </summary>
    private static bool IsHtml(HttpResponseMessage response, string body)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
            return true;

        return body.AsSpan().TrimStart().StartsWith("<");
    }

    /// <summary>
    ///     Fetches from a Glooko endpoint with retry logic and exponential backoff.
    ///     Throws rather than returning null once the attempts are spent, so a caller cannot mistake
    ///     an exhausted endpoint for one that legitimately had no data.
    /// </summary>
    /// <param name="maxRetries">Total attempts, not retries on top of a first try; clamped to a floor of one.</param>
    internal async Task<JsonElement?> FetchFromGlookoEndpointWithRetry(
        GlookoSyncContext context, string url, int maxRetries = 3)
    {
        HttpRequestException? lastException = null;

        return await ConnectorRetryLoop.RunAsync<JsonElement?>(
            async (attempt, _) =>
            {
                try
                {
                    var result = await FetchFromGlookoEndpoint(context, url);
                    if (result.HasValue)
                        return RetryStep<JsonElement?>.Complete(result);

                    _logger.LogWarning("Attempt {AttemptNumber} failed for {Url}", attempt + 1, url);
                }
                catch (GlookoSessionRejectedException)
                {
                    // The session or the patient code in the URL is what failed; retrying the same
                    // request fails the same way. The caller re-authenticates and rebuilds URLs.
                    throw;
                }
                catch (OutboundRefusedException ex) when (ex.IsFinal)
                {
                    // A request that was never sent fails the same way again, and
                    // FetchFromGlookoEndpoint has already recorded it.
                    throw;
                }
                catch (SourceFetchException ex) when (ex.Reason == ConnectorSyncReason.RateLimited)
                {
                    lastException = ex;
                    _logger.LogWarning("Rate limited (422) on attempt {AttemptNumber} for {Url}", attempt + 1, url);
                }
                catch (HttpRequestException ex)
                {
                    lastException = ex;
                    _logger.LogError(ex, "Attempt {AttemptNumber} failed for {Url}", attempt + 1, url);
                }
                catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
                {
                    _logger.LogError(ex, "Attempt {AttemptNumber} failed for {Url}", attempt + 1, url);
                    lastException = new HttpRequestException($"Request failed: {ex.Message}", ex);
                }

                return RetryStep<JsonElement?>.RetryAfterDelay;
            },
            RetryDelayStrategy,
            maxRetries,
            attempts =>
            {
                _logger.LogError("All {MaxRetries} attempts failed for {Url}", attempts, url);
                throw lastException ?? new HttpRequestException($"All {attempts} attempts failed for {url}");
            },
            context.CancellationToken,
            attempt => _logger.LogInformation("Applying retry backoff before retry {RetryNumber}", attempt + 2));
    }

    private static string ConstructV2Url(
        GlookoSyncContext context, string endpoint, DateTime startDate, DateTime endDate, GlookoSsv2Cursor cursor)
    {
        var patientCode = context.PatientCode;

        return $"{endpoint}?patient={patientCode}"
             + $"&startDate={IsoTimestamp.Format(startDate)}"
             + $"&endDate={IsoTimestamp.Format(endDate)}"
             + $"&lastGuid={cursor.LastGuid}"
             + $"&lastUpdatedAt={cursor.LastUpdatedAt}"
             + $"&limit={V2RecordLimit(startDate, endDate)}";
    }

    private static int V2RecordLimit(DateTime startDate, DateTime endDate) =>
        Math.Max(1, (int)Math.Ceiling((endDate - startDate).TotalMinutes / 5));

    private static string ConstructV3GraphUrl(GlookoSyncContext context, DateTime startDate, DateTime endDate)
    {
        var patientCode = context.PatientCode;

        var series = GlookoConstants.V3GraphSeries
            .Concat(GlookoConstants.V3PumpModeSeries);

        if (context.Config.V3IncludeCgmBackfill)
            series = series.Concat(GlookoConstants.V3CgmBackfillSeries);

        var seriesParams = string.Join("&", series.Select(s => $"series[]={s}"));

        return $"{GlookoConstants.V3GraphDataPath}?patient={patientCode}"
             + $"&startDate={IsoTimestamp.Format(startDate)}"
             + $"&endDate={IsoTimestamp.Format(endDate)}"
             + $"&{seriesParams}"
             + "&locale=en&insulinTooltips=false&filterBgReadings=false&splitByDay=false";
    }

    /// <summary>
    ///     Builds a v3 graph/data URL requesting ONLY the pump-mode series. Pump operating-mode spans
    ///     (auto/manual/sleep/exercise/...) have no SSV2 equivalent — verified against the decompiled app,
    ///     which only exposes aggregate mode percentages, never per-interval spans — so the SSV2 sync path
    ///     keeps this one slim v3 call for the mode timeline (a fraction of the full graph payload).
    /// </summary>
    private static string ConstructV3PumpModeUrl(
        GlookoSyncContext context, DateTime startDate, DateTime endDate)
    {
        var patientCode = context.PatientCode;
        var seriesParams = string.Join("&", GlookoConstants.V3PumpModeSeries.Select(s => $"series[]={s}"));

        return $"{GlookoConstants.V3GraphDataPath}?patient={patientCode}"
             + $"&startDate={IsoTimestamp.Format(startDate)}"
             + $"&endDate={IsoTimestamp.Format(endDate)}"
             + $"&{seriesParams}"
             + "&locale=en&insulinTooltips=false&filterBgReadings=false&splitByDay=false";
    }

    /// <summary>
    ///     Fetches ONLY the v3 pump-mode series (see <see cref="ConstructV3PumpModeUrl"/>). Returns null on
    ///     any failure, including a 403: SSV2 answers for the session's account, so a patient code the graph
    ///     refuses costs the modes and is not worth a new sign-in at every sync.
    /// </summary>
    private async Task<GlookoV3GraphResponse?> FetchV3PumpModeGraphAsync(
        GlookoSyncContext context, DateTime startDate, DateTime endDate)
    {
        try
        {
            var patientCode = EnsureAuthenticatedAndGetCode(context);
            if (patientCode == null) return null;

            var url = ConstructV3PumpModeUrl(context, startDate, endDate);
            var result = await FetchFromGlookoEndpointWithRetry(context, url);
            if (!result.HasValue) return null;

            return JsonSerializer.Deserialize<GlookoV3GraphResponse>(result.Value.GetRawText());
        }
        catch (Exception ex) when (ex is GlookoDataForbiddenException || ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Failed to fetch v3 pump-mode series; mode state spans skipped this pass",
                ConnectorSource);
            NoteRequestFailure(FetchFailure.Of(ex));
            return null;
        }
    }

    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        GlookoConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult
        {
            Success = true,
            Message = SyncSucceededMessage
        };

        try
        {
            // See GlookoSyncContext: this run's entire working state lives here, never on the service.
            var context = new GlookoSyncContext(config, ConnectorSource, _glookoLogger, Clock)
            {
                CancellationToken = cancellationToken
            };

            await ApplySessionAsync(context, session);

            var activeTypes = ResolveActiveTypes(request, config);

            var now = Clock.GetUtcNow().UtcDateTime;
            var start = config.UseSsv2Sync
                ? WindowStart(request, ResumeFamily.Glucose)
                : ConcreteWindowStart(request, ResumeFamily.Glucose);

            // Run the sync; if Glooko rejects the cached session (expired: 401 or its HTML sign-in
            // page) or the patient code (403 data_cant_view, e.g. the account was re-linked),
            // re-authenticate once and retry from scratch. A second rejection propagates to the
            // outer handler and fails the sync rather than looping.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await ConfigureTimezoneTimelineAsync(context, signedInAgain: attempt > 0, cancellationToken);

                    // The request window is real-UTC; Glooko queries expect fake-UTC (local wall-clock). Pad by
                    // a day each side so a non-zero offset between the two never clips edge data (dedup absorbs
                    // the overlap). Only SSV2 reads from an open start: its cursors begin at the account's first
                    // record. A run that moves stored rows starts at the newest, which IOB and COB read, so they are
                    // right even when it stops at its time limit.
                    DateTime? from = start is { } bound ? context.TimeMapper.ToGlookoTime(bound).AddDays(-1) : null;
                    var to = context.TimeMapper.ToGlookoTime(request.To ?? now).AddDays(1);

                    List<(DateTime From, DateTime To)> chunks = from is { } chunkFrom
                        ? (context.UnwalkedRecordZones is null
                            ? DateChunker.Chunk(chunkFrom, to, GlookoConstants.SyncChunkSize)
                            : DateChunker.ChunkNewestFirst(chunkFrom, to, GlookoConstants.SyncChunkSize)).ToList()
                        : [];

                    _logger.LogInformation(
                        "[{ConnectorSource}] Syncing {From} to {To:yyyy-MM-dd} in {ChunkCount} chunk(s)",
                        ConnectorSource, from?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "the first record",
                        to, chunks.Count);

                    // A request carrying an explicit end is a reset/backfill: it rescans its window
                    // from the start. An open-ended background sync resumes incrementally.
                    await RunSyncPassAsync(
                        context, from, to, !request.To.HasValue, chunks, activeTypes, result, cancellationToken);
                    LogV3Doses(context);
                    context.ClockCheck.Log(_logger, ConnectorSource);
                    context.RepeatedHourCheck.Log(_logger, ConnectorSource);
                    LogReplacedDoses(context);
                    LogFoods(context, result);
                    break;
                }
                catch (GlookoSessionRejectedException ex) when (attempt == 0)
                {
                    _logger.LogWarning(ex,
                        "[{ConnectorSource}] Glooko rejected the cached session for patient code {Code}. "
                        + "Invalidating it and re-authenticating.",
                        ConnectorSource, context.PatientCode);

                    context.ClearSessionAndProfile();

                    if (!await session.ReauthenticateAsync())
                    {
                        result.Success = false;
                        result.Reason = SignInFailure;
                        result.Message = "Re-authentication failed after Glooko denied data access";
                        result.Errors.Add("Re-authentication failed after Glooko rejected the session");
                        break;
                    }

                    await ApplySessionAsync(context, session);

                    // Drop partial results from the aborted pass; the retry re-syncs from scratch
                    // with the refreshed patient code, but for the SSV2 feeds the pass was done with.
                    context.SettledFeeds.ResetTo(result);
                    result.Errors.Clear();
                    result.Success = true;
                    result.Reason = null;
                    result.Message = SyncSucceededMessage;
                    NoteRequestFailure(null);

                    _logger.LogInformation(
                        "[{ConnectorSource}] Re-authenticated; retrying sync with patient code {Code}",
                        ConnectorSource, context.PatientCode);
                }
            }

            if ((ReadEverything(result) || context.OnlyPumpModesUnread) && request.To is null)
            {
                var fullWalk = start <= FullWalkStart(now);
                if (fullWalk && activeTypes.Contains(SyncDataType.Glucose))
                    await RecordWalkAsync(
                        GlookoConstants.GlucoseWalkZonesKey, context.UnwalkedGlucoseZones, cancellationToken);
                if ((fullWalk || config.UseSsv2Sync) && !context.InsulinLeftBehind && CoversEveryType(request, config))
                    await RecordWalkAsync(RecordWalkKey(config), context.UnwalkedRecordZones, cancellationToken);
            }

            return result;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            var refused = TrackIfRefused(ex, "The batch sync");
            if (!refused)
                _logger.LogError(ex, "Error during Glooko batch sync");
            RecordError(result, ex, ex.Message);
            if (ex is TimeZoneFailureException failure)
                result.Reason = failure.Reason;
            result.Message = refused ? ex.Message : "Sync failed with exception";
            return result;
        }
    }

    private static string RecordWalkKey(GlookoConnectorConfiguration config) =>
        config.UseSsv2Sync ? GlookoConstants.Ssv2ReadZonesKey : GlookoConstants.RecordWalkZonesKey;

    private Task RecordWalkAsync(
        string key, IReadOnlyList<ConnectorProfileZone>? zones, CancellationToken cancellationToken) =>
        zones is null
            ? Task.CompletedTask
            : WriteStateBestEffortAsync(
                $"record the time zones of the walk ({key})",
                () => SetVendorStateAsync(key, zones, cancellationToken),
                cancellationToken);

    /// <summary>
    ///     Whether the run read all it asked for. A glucose unit that Glooko does not give for the pump settings can stay
    ///     missing for good, and reading the history again at every run would not find it.
    /// </summary>
    private static bool ReadEverything(SyncResult result) =>
        result.Success || result is { Reason: ConnectorSyncReason.GlookoSettingsUnitUnknown, Errors.Count: 1 };

    /// <summary>Whether <paramref name="request"/> syncs every type the tenant has switched on.</summary>
    private bool CoversEveryType(SyncRequest request, GlookoConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).SetEquals(ResolveActiveTypes(new SyncRequest(), config));

    /// <summary>Where a full walk from <paramref name="now"/> starts.</summary>
    public static DateTime FullWalkStart(DateTime now) =>
        HistoryStartAt(now) ?? throw new InvalidOperationException("Glooko declares no history reach.");

    /// <remarks>The schedule's stamps choose the window of every type a scheduled run reads.</remarks>
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps =>
        new Dictionary<string, IReadOnlyCollection<SyncDataType>>
        {
            [GlookoConstants.FullWalkStamp] = SupportedDataTypes,
            [GlookoConstants.FullWalkAttemptStamp] = SupportedDataTypes,
            [GlookoConstants.LookbackReadStamp] = SupportedDataTypes,
            [GlookoConstants.PumpModeFullWalkStamp] = [SyncDataType.StateSpans],
            [GlookoConstants.PumpModeFullWalkAttemptStamp] = [SyncDataType.StateSpans],
            [GlookoConstants.PumpModeLookbackReadStamp] = [SyncDataType.StateSpans],
        };

    /// <summary>
    ///     What the scheduled run's window reads: SSV2's glucose point. A tiered window and a caller's
    ///     bound read none.
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, GlookoConnectorConfiguration config) =>
        !request.Resume.Scheduled ? []
        : config.UseSsv2Sync ? WindowResumesFrom(request, ResumeFamily.Glucose)
        : [];

    /// <summary>
    ///     The scheduled sync's window policy.
    /// </summary>
    /// <remarks>
    ///     The base resumes each family from its own newest stored record. Most Glooko accounts
    ///     never store one (CGM backfill is off by default), so that resolves to the six-month
    ///     <see cref="BaseConnectorService{TConfig}.FirstSyncStart"/> on every run; and where one
    ///     exists it says nothing about what is still to come, because Glooko posts pump data in
    ///     batches days after the fact. The connector therefore reads <see cref="GlookoConstants.ShortWindow"/>
    ///     on most runs, the fixed <see cref="GlookoConnectorConfiguration.LookbackDays"/> once per
    ///     <see cref="GlookoConstants.LookbackReadInterval"/>, and the floor once per
    ///     <see cref="GlookoConstants.FullWalkInterval"/>. A lookback read is recorded only once it
    ///     succeeded, so a failed one is read again next cycle. The walk is recorded only once it has
    ///     succeeded, so a run that stopped at a failed chunk is walked again — after
    ///     <see cref="GlookoConstants.FullWalkRetryInterval"/>, not on every cycle, so a persistently
    ///     failing window cannot reinstate the per-cycle cost the schedule exists to remove. The
    ///     schedule's stamps choose the window of every type, so a run narrowed to some types records
    ///     none of them: the types it left out are still owed their walk and lookback.
    ///     <para>
    ///     SSV2 resumes every resource from its own cursor and ignores the bound on a scheduled run,
    ///     so it takes the base's points. Its pump modes have no cursor and are read on the same schedule, with
    ///     stamps of their own (<see cref="SyncPumpModesAsync"/>).
    ///     </para>
    /// </remarks>
    protected override async Task<SyncResult> RunScheduledAsync(
        SyncRequest request,
        ResumePoints resume,
        Func<ResumePoints, Task<SyncResult>> run,
        GlookoConnectorConfiguration config,
        CancellationToken cancellationToken)
    {
        if (config.UseSsv2Sync)
        {
            var read = await run(resume);
            if (ReadEverything(read) && CoversEveryType(request, config))
                await RecordImportedAsync(config, cancellationToken);
            return read;
        }

        var now = Clock.GetUtcNow().UtcDateTime;
        var tier = await ResolveWindowTierAsync(RunSchedule, now, cancellationToken);
        var from = WindowStartOf(tier, now, config);

        _logger.LogInformation(
            "[{ConnectorSource}] Scheduled sync reaches back to {From:yyyy-MM-dd} ({Mode})",
            ConnectorSource, from, tier);

        var coversEveryType = CoversEveryType(request, config);

        if (coversEveryType)
            await RecordAttemptAsync(RunSchedule, tier, now, cancellationToken);

        var result = await run(resume.StartingAt(from));

        if (ReadEverything(result) && coversEveryType)
        {
            await RecordReadAsync(RunSchedule, tier, now, cancellationToken);
            if (tier == GlookoWindowTier.FullWalk)
                await RecordImportedAsync(config, cancellationToken);
        }

        return result;
    }

    /// <summary>Ends what a change of the mode began (<see cref="GlookoReadState.Importing"/>): all it deleted is read again.</summary>
    private async Task RecordImportedAsync(GlookoConnectorConfiguration config, CancellationToken cancellationToken)
    {
        if (config.ReadState is not { } state)
            return;

        // Carbs that are off, or the delete of which stopped, can still come back.
        var carbsAreRead = config.IsDataTypeEnabled(SyncDataType.CarbIntake)
            && !(state.DeleteStopped && state.StoppedKinds?.Contains(nameof(CarbIntake)) != false);
        if (carbsAreRead && !state.FoodsReturned && !await ReturnFoodsAsync(complete: true, cancellationToken))
            return;

        var ended = state with { Importing = false, FoodsReturned = state.FoodsReturned || carbsAreRead };
        if (ended != state)
            await WriteStateBestEffortAsync(
                "record that the records of the mode are imported",
                async () =>
                {
                    // A delete of all the data during the run ended the state.
                    var stored = await VendorStateAsync<GlookoReadState>(ConnectorVendorStateKeys.ReadMode, cancellationToken);
                    if (stored is not null && JsonNode.DeepEquals(stored.ToJson(), state.ToJson()))
                        await SetVendorStateAsync(ConnectorVendorStateKeys.ReadMode, ended, cancellationToken);
                },
                cancellationToken);
    }

    /// <summary>The stamps one schedule of short windows, lookbacks and full walks is kept under.</summary>
    private sealed record WindowSchedule(string FullWalk, string FullWalkAttempt, string LookbackRead);

    private static readonly WindowSchedule RunSchedule = new(
        GlookoConstants.FullWalkStamp, GlookoConstants.FullWalkAttemptStamp, GlookoConstants.LookbackReadStamp);

    private static readonly WindowSchedule PumpModeSchedule = new(
        GlookoConstants.PumpModeFullWalkStamp, GlookoConstants.PumpModeFullWalkAttemptStamp,
        GlookoConstants.PumpModeLookbackReadStamp);

    private static DateTime WindowStartOf(GlookoWindowTier tier, DateTime now, GlookoConnectorConfiguration config) =>
        tier switch
        {
            GlookoWindowTier.FullWalk => FullWalkStart(now),
            GlookoWindowTier.Lookback => now.AddDays(-config.LookbackDays),
            _ => now - GlookoConstants.ShortWindow,
        };

    private async Task RecordAttemptAsync(
        WindowSchedule schedule, GlookoWindowTier tier, DateTime now, CancellationToken cancellationToken)
    {
        if (tier == GlookoWindowTier.FullWalk)
            await RecordStampAsync(schedule.FullWalkAttempt, now, cancellationToken);
    }

    private async Task RecordReadAsync(
        WindowSchedule schedule, GlookoWindowTier tier, DateTime now, CancellationToken cancellationToken)
    {
        if (tier == GlookoWindowTier.FullWalk)
            await RecordStampAsync(schedule.FullWalk, now, cancellationToken);
        if (tier != GlookoWindowTier.Short)
            await RecordStampAsync(schedule.LookbackRead, now, cancellationToken);
    }

    /// <summary>
    ///     Which window the scheduled run reads. A full walk is due when the last completed walk is
    ///     older than its interval and the last attempt older than its retry interval; otherwise the
    ///     lookback is due when the last completed lookback read is older than
    ///     <see cref="GlookoConstants.LookbackReadInterval"/>. A store that cannot be read walks, so a
    ///     transient fault costs one extra walk rather than a missed one.
    /// </summary>
    private Task<GlookoWindowTier> ResolveWindowTierAsync(
        WindowSchedule schedule, DateTime now, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync(
            "read the sync schedule; walking",
            GlookoWindowTier.FullWalk,
            async () =>
            {
                var completed = await ResumeStampAsync(schedule.FullWalk, cancellationToken);
                if (FullWalkSchedule.IsDue(completed, GlookoConstants.FullWalkInterval, now))
                {
                    var attempted = await ResumeStampAsync(schedule.FullWalkAttempt, cancellationToken);
                    if (FullWalkSchedule.IsDue(attempted, GlookoConstants.FullWalkRetryInterval, now))
                        return GlookoWindowTier.FullWalk;
                }

                var lookback = await ResumeStampAsync(schedule.LookbackRead, cancellationToken);
                return FullWalkSchedule.IsDue(lookback, GlookoConstants.LookbackReadInterval, now)
                    ? GlookoWindowTier.Lookback
                    : GlookoWindowTier.Short;
            },
            cancellationToken);

    /// <summary>
    ///     Stamps <paramref name="stamp"/> with <paramref name="at"/>. A store that cannot be
    ///     written does not fail the sync; while it stays unwritable the schedule cannot remember the
    ///     read it stamps and every scheduled run repeats it, which is what the warning is for.
    /// </summary>
    private Task RecordStampAsync(string stamp, DateTime at, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            $"record the sync stamp ({stamp})",
            () => SetResumeStampAsync(stamp, at, cancellationToken),
            cancellationToken);

    /// <summary>
    ///     Runs one full sync pass: every date chunk followed by the profile/device-settings fetch,
    ///     or the single cursor-driven SSV2 pass when the tenant is on it.
    ///     Throws <see cref="GlookoSessionRejectedException"/> when Glooko rejects the session or the
    ///     patient code, so the caller can re-authenticate and retry with a fresh session and code.
    /// </summary>
    private async Task RunSyncPassAsync(
        GlookoSyncContext context,
        DateTime? from,
        DateTime to,
        bool incremental,
        List<(DateTime From, DateTime To)> chunks,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        context.InsulinHeld = false;
        // A settled feed is not read again, so insulin it left behind stays so for this run.
        context.InsulinLeftBehind &= context.SettledFeeds.Any;
        context.V3BolusDoses.Clear();
        if (!context.SettledFeeds.Any)
            context.ClockCheck.Clear();
        context.ReplacedBoluses = context.ReplacedCarbs = context.ReplacedBasals = context.RemovedBoluses = 0;
        if (!context.SettledFeeds.Contains(GlookoConstants.FoodsPath))
            context.FoodCounts = new GlookoFoodCounts();

        // SSV2 resumes from each resource's stored cursor rather than a date window, so it runs
        // once for the whole pass instead of per chunk, and brings its own profile source.
        if (context.Config.UseSsv2Sync)
        {
            await FetchAndMapViaSsv2Async(context, from, to, incremental, activeTypes, result, cancellationToken);
            return;
        }

        for (var i = 0; i < chunks.Count; i++)
        {
            var (chunkFrom, chunkTo) = chunks[i];
            context.InsulinHeld = false;

            await ReportSyncMessageAsync(SyncMessageType.FetchingData,
                new()
                {
                    ["from"] = chunkFrom.ToString("MMM dd", CultureInfo.InvariantCulture),
                    ["to"] = chunkTo.ToString("MMM dd", CultureInfo.InvariantCulture),
                    ["chunk"] = $"{i + 1}/{chunks.Count}",
                },
                cancellationToken);

            var chunkSuccess = context.Config.UseV3Api
                ? await FetchAndMapViaV3Async(context, chunkFrom, chunkTo, activeTypes, result, cancellationToken)
                : await FetchAndMapViaV2Async(context, chunkFrom, chunkTo, activeTypes, result, cancellationToken);

            if (!chunkSuccess)
            {
                _logger.LogWarning(
                    "[{ConnectorSource}] Chunk {Chunk}/{Total} ({From:yyyy-MM-dd} to {To:yyyy-MM-dd}) failed, stopping sync",
                    ConnectorSource, i + 1, chunks.Count, chunkFrom, chunkTo);
                RecordFetchFailure(
                    result,
                    $"Chunk {i + 1}/{chunks.Count} failed ({chunkFrom:yyyy-MM-dd} to {chunkTo:yyyy-MM-dd})",
                    RequestFailure);
                result.Message = "A chunk failed to fetch";
                return;
            }

            _logger.LogInformation(
                "[{ConnectorSource}] Completed chunk {Chunk}/{Total} ({From:yyyy-MM-dd} to {To:yyyy-MM-dd})",
                ConnectorSource, i + 1, chunks.Count, chunkFrom, chunkTo);
        }

        // Profiles (V3 device settings — used in both modes, no V2 equivalent)
        await ReportSyncMessageAsync(SyncMessageType.ProcessingDataType,
            new() { ["dataType"] = SyncDataType.Profiles.ToString() }, cancellationToken);

        if (activeTypes.Contains(SyncDataType.Profiles))
        {
            await TryProfilesAsync(async () =>
            {
                var deviceSettings = await FetchV3DeviceSettingsAsync(context);
                if (deviceSettings is null)
                {
                    RecordFetchFailure(result, SyncDataType.Profiles, activeTypes);
                }
                else
                {
                    var (ownerKnown, bareKeyOwner) = await ProfileBareKeyOwnerAsync(
                        context.ProfileMapper.FirstMappedPump(deviceSettings), cancellationToken);
                    if (!ownerKnown)
                        RecordFetchFailure(
                            result, SyncDataType.Profiles, activeTypes, failure: ConnectorSyncReason.PublishFailed);
                    else if (await StorableProfilesAsync(
                                 result, activeTypes,
                                 context.ProfileMapper.TransformDeviceSettingsToProfiles(
                                     deviceSettings, await GlucoseUnitAsync(context), bareKeyOwner),
                                 cancellationToken) is { Profiles: { } profiles })
                        await PublishProfilesAsync(profiles);

                    await PublishRecordTypeAsync(result, activeTypes,
                        context.ProfileMapper.TransformDeviceSettingsToProfileActivations(deviceSettings),
                        context.Config, cancellationToken,
                        "device settings");
                }
            });
        }

        // One document that cannot be stored refuses the whole batch, so the documents are then published one by one,
        // and it costs neither the others nor the changes of the active profile.
        async Task PublishProfilesAsync(List<Profile> profiles)
        {
            Task PublishAsync(List<Profile> part) => PublishRecordTypeAsync(
                result, activeTypes, part, context.Config, cancellationToken, "from device settings");

            if (profiles.Count != 1 && await TryProfilesAsync(() => PublishAsync(profiles), record: false))
                return;
            foreach (var profile in profiles)
                await TryProfilesAsync(() => PublishAsync([profile]));
        }

        async Task<bool> TryProfilesAsync(Func<Task> step, bool record = true)
        {
            try
            {
                await step();
                return true;
            }
            catch (Exception profileEx) when (profileEx is not GlookoSessionRejectedException
                                              && ConnectorFaults.IsSourceFailure(profileEx, cancellationToken))
            {
                _logger.LogWarning(profileEx, "[{ConnectorSource}] Failed to fetch/publish profile data", ConnectorSource);
                if (record)
                    RecordFetchFailure(result, SyncDataType.Profiles, activeTypes, failure: FetchFailure.Of(profileEx));
                return false;
            }
        }
    }

    /// <summary>
    ///     Fetches from all V2 endpoints, maps each record type, and publishes inline.
    /// </summary>
    private async Task<bool> FetchAndMapViaV2Async(
        GlookoSyncContext context,
        DateTime fromDate,
        DateTime toDate,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        var batchData = await FetchBatchDataAsync(context, fromDate, toDate, activeTypes, result);
        if (batchData == null) return false;

        await MapAndPublishV2BatchAsync(context, batchData, new GlookoBasalRead((fromDate, toDate), ShortBasalFeeds(context), []),
            activeTypes, result, cancellationToken);
        return true;
    }

    /// <summary>
    ///     Maps and publishes a populated <see cref="GlookoBatchData"/> (glucose, manual BG, treatments,
    ///     foods, state spans, temp basals). Shared by the date-windowed V2 path and the SSV2 cursor
    ///     path, which differ only in how the batch is fetched.
    /// </summary>
    /// <returns>Whether every publish the batch made reached the tenant, or had nothing to publish.</returns>
    private async Task<bool> MapAndPublishV2BatchAsync(
        GlookoSyncContext context,
        GlookoBatchData batchData,
        GlookoBasalRead basalRead,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        var config = context.Config;

        var landed = true;
        context.ClockCheck.Add("food timestamp", batchData.Foods, food => food.Timestamp);
        CheckRepeatedHour(context.RepeatedHourCheck, batchData);

        var sensorGlucose = context.SensorGlucoseMapper.TransformBatchDataToSensorGlucose(batchData).ToList();
        landed &= Landed(activeTypes, SyncDataType.Glucose, sensorGlucose,
            await PublishSensorGlucoseAsync(context, sensorGlucose, result, activeTypes, cancellationToken))
            && await RemoveDeletedGlucoseAsync(
                activeTypes, context.SensorGlucoseMapper.DeletedIds(batchData.Readings ?? []), cancellationToken);

        var bgChecks = context.SensorGlucoseMapper.TransformBatchDataToBGChecks(batchData).ToList();
        landed &= Landed(activeTypes, SyncDataType.ManualBG, bgChecks,
            await PublishFeedsAsync(context, result, activeTypes, bgChecks, check => check.Timestamp, cancellationToken,
                GlookoConstants.MeterReadingsPath))
            && await RemoveDeletedTreatmentsAsync(
                activeTypes, SyncDataType.ManualBG, context.SensorGlucoseMapper.DeletedIds(batchData.MeterReadings ?? []),
                cancellationToken);

        var foodsHoldAll = context.FeedsReadInFull.Contains(GlookoConstants.FoodsPath)
            && !context.FeedsReadFromCursor.Contains(GlookoConstants.FoodsPath);
        CountFoods(context, batchData);
        landed &= await NumberFoodsAsync(context, batchData, foodsHoldAll, activeTypes, result, cancellationToken);

        var (boluses, carbs, _) = context.V4TreatmentMapper.MapBatchData(batchData);
        var tempBasals = context.TempBasalMapper.TransformV2ToTempBasals(batchData);
        var (leftOutBoluses, leftOutCarbs) = MovesRows ? context.V4TreatmentMapper.LeftOutRows(batchData) : ([], []);

        await MoveStoredInsulinAsync(
            context, result, activeTypes, UnreadFeeds(context, PumpInsulinFeeds), tempBasals.Spans,
            [.. boluses, .. leftOutBoluses], [], cancellationToken);
        landed &= await MoveLeftOutBolusesAsync(result, activeTypes, leftOutBoluses, cancellationToken);

        landed &= await ReplaceChangedDosesAsync(
            context, result, activeTypes, context.V4TreatmentMapper.Doses(batchData),
            context.FeedsReadInFull.Contains(GlookoConstants.NormalBolusesPath) && basalRead.Window is { } window
                ? (window.From + GlookoConstants.UnsureWindowStart, window.To)
                : null,
            boluses, carbs, cancellationToken);

        var deleted = context.V4TreatmentMapper.DeletedRows(batchData, boluses, carbs);

        landed &= Landed(activeTypes, SyncDataType.Boluses, boluses,
            await PublishInsulinAsync(context,
                () => PublishFeedsAsync(context, result, activeTypes, boluses, bolus => bolus.Timestamp, cancellationToken,
                    GlookoConstants.NormalBolusesPath)));

        var foodEntryImports = batchData.Foods is { Length: > 0 }
            ? context.V4TreatmentMapper.MapFoodsToConnectorEntries(batchData) : [];
        var linksRead = !activeTypes.Contains(SyncDataType.CarbIntake)
            || await LeaveOutLinkedFoodsAsync(carbs, foodEntryImports, result, cancellationToken);
        landed &= linksRead;

        // When the links could not be read, the next sync stores the carbs.
        foreach (var import in foodEntryImports)
            import.Entry.BringsItsCarbs = activeTypes.Contains(SyncDataType.CarbIntake)
                && import.CarbIntakeLegacyId is { } legacyId && (!linksRead || carbs.Exists(carb => carb.LegacyId == legacyId));
        // Before the carbs: stored without its entry, a food without a guid has no name for a later sync to know it by.
        var foodEntries = await PublishFoodEntriesAsync(foodEntryImports, config, result, activeTypes, cancellationToken);
        if (foodEntries is null)
        {
            landed = false;
            if (!foodsHoldAll
                && carbs.RemoveAll(carb => batchData.FoodNumbers?.CarbIntakeIds.Contains(carb.LegacyId!) == true) > 0
                && activeTypes.Contains(SyncDataType.CarbIntake))
                RecordPublishOutcome(result, SyncDataType.CarbIntake, 0, success: false);
        }

        landed &= Landed(activeTypes, SyncDataType.CarbIntake, carbs,
            await PublishFeedsAsync(context, result, activeTypes, carbs, intake => intake.Timestamp, cancellationToken,
                GlookoConstants.NormalBolusesPath, GlookoConstants.FoodsPath));
        landed &= await MoveRowsAsync(result, activeTypes, SyncDataType.CarbIntake, leftOutCarbs,
            (treatments, rows) => treatments.RedateCarbIntakesAsync(rows, ConnectorSource, cancellationToken));

        TakeDoses(activeTypes, SyncDataType.Boluses, context.V4TreatmentMapper.DoseRecords(batchData), "boluses");

        if (activeTypes.Contains(SyncDataType.Food) || activeTypes.Contains(SyncDataType.CarbIntake))
            TakeFoods(context.V4TreatmentMapper.FoodRecords(batchData));

        // After the carbs above, so a carb intake this batch inserts is stored when its foods are attributed.
        var foodsReturned = await ReturnFoodsAsync(config, result, activeTypes, cancellationToken);
        landed &= foodsReturned;
        if (foodsReturned)
            await AttributeFoodEntriesAsync(foodEntryImports, foodEntries ?? [], cancellationToken);

        var stateSpans = context.StateSpanMapper.TransformV2ToStateSpans(batchData);
        var modesLanded = Landed(activeTypes, SyncDataType.StateSpans, stateSpans,
            await PublishFeedsAsync(context, result, activeTypes, stateSpans, span => span.StartTimestamp, cancellationToken,
                GlookoConstants.SuspendBasalsPath));

        TakeTempBasals(activeTypes, tempBasals);
        landed &= modesLanded & await MoveBasalsToPumpClockAsync(result, activeTypes, tempBasals, cancellationToken);
        var basalsLanded = Landed(activeTypes, SyncDataType.TempBasals, tempBasals.Spans,
            await PublishTempBasalsAsync(context, result, activeTypes, tempBasals, basalRead, cancellationToken));
        landed &= basalsLanded;

        landed &= await RemoveDeletedAsync(
            activeTypes, SyncDataType.StateSpans, context.StateSpanMapper.DeletedV2StateSpans(batchData),
            (publisher, ids) => publisher.Metadata.WithdrawStateSpansAsync(
                ConnectorSource, StateSpanCategory.PumpMode, ids, cancellationToken));
        landed &= await RemoveDeletedAsync(
            activeTypes, SyncDataType.TempBasals, tempBasals.DeletedIds,
            (publisher, ids) => publisher.Treatments.DeleteTempBasalsAsync(ConnectorSource, ids, cancellationToken),
            held: context.InsulinHeld);
        if (basalRead is { Window: not null, ShortFeeds.Count: 0 })
        {
            landed &= !basalsLanded || await RemoveUnrepeatedBasalsAsync(context, activeTypes, tempBasals, cancellationToken);
            landed &= !modesLanded || await RemoveUnrepeatedModesAsync(activeTypes, stateSpans, cancellationToken);
        }

        return landed && await RemoveDeletedDosesAsync(context, activeTypes, deleted, cancellationToken);
    }

    /// <summary>
    ///     Removes the stored doses, carbs and food entries that Glooko sent as deleted. It comes after every publish of
    ///     the batch, and only when they landed: a dose that Glooko changed can come as a deleted record and a new one, and must not be
    ///     missing in between.
    /// </summary>
    /// <returns>Whether they were removed, or there was nothing to remove.</returns>
    private async Task<bool> RemoveDeletedDosesAsync(
        GlookoSyncContext context, HashSet<SyncDataType> activeTypes, GlookoDeletedRows deleted,
        CancellationToken cancellationToken)
    {
        var removed = await RemoveAsync(SyncDataType.Boluses, deleted.Boluses, held: context.InsulinHeld);
        removed &= await RemoveAsync(SyncDataType.BasalInjections, deleted.BasalInjections, held: context.InsulinHeld);
        removed &= await RemoveAsync(SyncDataType.CarbIntake, deleted.Carbs, held: false);
        return removed & await RemoveDeletedAsync(
            activeTypes, SyncDataType.Food, deleted.FoodEntries,
            (publisher, ids) => publisher.Metadata.WithdrawConnectorFoodEntriesAsync(ConnectorSource, ids, cancellationToken));

        Task<bool> RemoveAsync(SyncDataType type, IReadOnlySet<string> ids, bool held) =>
            RemoveDeletedTreatmentsAsync(activeTypes, type, ids, cancellationToken, held);
    }

    /// <inheritdoc cref="RemoveDeletedAsync"/>
    private Task<bool> RemoveDeletedTreatmentsAsync(
        HashSet<SyncDataType> activeTypes, SyncDataType type, IReadOnlySet<string> deletedIds,
        CancellationToken cancellationToken, bool held = false) =>
        RemoveDeletedAsync(
            activeTypes, type, deletedIds,
            (publisher, ids) => publisher.Treatments.WithdrawTreatmentsAsync(type, ConnectorSource, ids, cancellationToken), held);

    /// <inheritdoc cref="RemoveDeletedAsync"/>
    private Task<bool> RemoveDeletedGlucoseAsync(
        HashSet<SyncDataType> activeTypes, IReadOnlySet<string> deletedIds, CancellationToken cancellationToken) =>
        RemoveDeletedAsync(
            activeTypes, SyncDataType.Glucose, deletedIds,
            (publisher, ids) => publisher.Copied.DeleteAsync<SensorGlucose>(ConnectorSource, ids, cancellationToken));

    /// <summary>
    ///     Removes the stored rows of records Glooko sent as deleted. A windowed read also removes a span it no
    ///     longer finds, but a read from a cursor holds only what changed, so this is its one way to learn of a deletion.
    /// </summary>
    /// <param name="held">Whether the batch changes no stored insulin (<see cref="GlookoSyncContext.InsulinHeld"/>).</param>
    /// <returns>Whether they were removed, or there was nothing to remove.</returns>
    private async Task<bool> RemoveDeletedAsync(
        HashSet<SyncDataType> activeTypes, SyncDataType type, IReadOnlySet<string> deletedIds,
        Func<IConnectorPublisher, IReadOnlySet<string>, Task<int>> remove, bool held = false)
    {
        if (deletedIds.Count == 0 || !activeTypes.Contains(type))
            return true;
        if (held || Publisher is not { IsAvailable: true } publisher)
            return false;

        var removed = 0;
        foreach (var ids in deletedIds.Chunk(GlookoConstants.Ssv2PageSize))
            removed += await remove(publisher, ids.ToHashSet());
        if (removed > 0)
            _logger.LogInformation(
                "[{ConnectorSource}] Removed {Count} {Type} records that Glooko no longer gives", ConnectorSource, removed, type);
        return true;
    }

    /// <summary>
    ///     Removes the stored basals of a second showing (<see cref="GlookoRepeatedHour"/>) that a complete read no longer
    ///     gives, in a run that moves rows: in the new zone that hour can come once. The basal of the first showing keeps
    ///     its id and moves, and the other one would stay at the old time beside it.
    /// </summary>
    private Task<bool> RemoveUnrepeatedBasalsAsync(
        GlookoSyncContext context, HashSet<SyncDataType> activeTypes, GlookoTempBasals tempBasals, CancellationToken cancellationToken) =>
        !MovesRows || tempBasals.SkippedRecords > 0
            ? Task.FromResult(true)
            : RemoveDeletedAsync(
                activeTypes, SyncDataType.TempBasals,
                GlookoTempBasalId.WithoutSecond(tempBasals.Spans.Select(span => span.LegacyId!).Concat(tempBasals.LeftOutIds)),
                (publisher, ids) => publisher.Treatments.DeleteTempBasalsAsync(ConnectorSource, ids, cancellationToken),
                held: context.InsulinHeld);

    /// <summary>As <see cref="RemoveUnrepeatedBasalsAsync"/>, for the pump modes.</summary>
    private async Task<bool> RemoveUnrepeatedModesAsync(
        HashSet<SyncDataType> activeTypes, GlookoStateSpans modes, CancellationToken cancellationToken)
    {
        if (!MovesRows || modes.SkippedRecords > 0)
            return true;

        var removed = true;
        foreach (var ofCategory in modes.GroupBy(mode => mode.Category, mode => mode.OriginalId!))
            removed &= await RemoveDeletedAsync(
                activeTypes, SyncDataType.StateSpans, GlookoTempBasalId.WithoutSecond(ofCategory),
                (publisher, ids) => publisher.Metadata.WithdrawStateSpansAsync(ConnectorSource, ofCategory.Key, ids, cancellationToken));
        return removed;
    }

    /// <summary>A Glooko feed that carries insulin.</summary>
    /// <param name="Id">Its V2 or SSV2 path, or the name of its V3 series.</param>
    /// <param name="Name">What an error calls it.</param>
    /// <param name="Types">The insulin types it carries.</param>
    private sealed record InsulinFeed(string Id, string Name, IReadOnlyList<SyncDataType> Types);

    /// <summary>The V2 and SSV2 feeds the stored temp basals and pump boluses are read again from.</summary>
    private static readonly InsulinFeed[] PumpInsulinFeeds =
    [
        new(GlookoConstants.ScheduledBasalsPath, "scheduled basals", [SyncDataType.TempBasals]),
        new(GlookoConstants.TemporaryBasalsPath, "temporary basals", [SyncDataType.TempBasals]),
        new(GlookoConstants.SuspendBasalsPath, "suspended basals", [SyncDataType.TempBasals]),
        new(GlookoConstants.NormalBolusesPath, "boluses", [SyncDataType.Boluses]),
    ];

    private static readonly InsulinFeed[] PenInsulinFeeds =
    [
        new(GlookoConstants.Ssv2InjectionBolusesPath, "pen boluses", [SyncDataType.Boluses]),
        new(GlookoConstants.Ssv2InjectionBasalsPath, "pen basal doses", [SyncDataType.BasalInjections]),
    ];

    private static readonly InsulinFeed[] LoggedInsulinFeeds =
    [
        new(GlookoConstants.Ssv2InsulinEventsPath, "insulin logged in the app",
            [SyncDataType.Boluses, SyncDataType.BasalInjections]),
    ];

    private static readonly SyncDataType[] InsulinTypes =
        [SyncDataType.Boluses, SyncDataType.TempBasals, SyncDataType.BasalInjections];

    private static IReadOnlyList<InsulinFeed> UnreadFeeds(GlookoSyncContext context, InsulinFeed[] feeds) =>
        [.. feeds.Where(feed => context.FailedFeeds.Contains(feed.Id))];

    /// <summary>
    ///     Moves the stored insulin of a batch to the times this run reads, before any of it is published and
    ///     while the zones have not been walked (<see cref="GlookoSyncContext.UnwalkedRecordZones"/>). When it
    ///     cannot all be moved, the chunk stores no insulin from there on
    ///     (<see cref="GlookoSyncContext.InsulinHeld"/>) and the run fails with the reason.
    /// </summary>
    /// <remarks>
    ///     A publish moves a stored bolus and skips a stored temp basal, so the basals go first. A type the run
    ///     does not sync is moved too: a move only updates a stored row. A feed Glooko did not answer for holds the
    ///     insulin only while a type it carries is synced, and for <see cref="GlookoConstants.UnreadInsulinHold"/>
    ///     at most. After that its stored rows stay at the hour they had until it answers again. One that carries no
    ///     synced type holds nothing and does not keep the zones unwalked. A move sets a time and shifts none, so a
    ///     run that fails before the zones are recorded as walked can be repeated.
    /// </remarks>
    /// <param name="unread">The insulin feeds of the batch that Glooko did not answer for.</param>
    private async Task MoveStoredInsulinAsync(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes,
        IReadOnlyList<InsulinFeed> unread, IReadOnlyList<TempBasal> spans, IReadOnlyList<Bolus> boluses,
        IReadOnlyList<BasalInjection> injections, CancellationToken cancellationToken)
    {
        if (context.UnwalkedRecordZones is not { } zones || context.InsulinHeld)
            return;

        var holding = unread.Where(feed => feed.Types.Any(activeTypes.Contains)).Select(feed => feed.Name).ToList();
        context.InsulinLeftBehind |= holding.Count > 0;

        var heldUntil = zones[0].SeenAt + GlookoConstants.UnreadInsulinHold;
        if (holding.Count > 0 && Clock.GetUtcNow().UtcDateTime < heldUntil)
        {
            var until = heldUntil.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            HoldInsulin(
                $"Insulin from Glooko is not arriving. Glooko did not send this data: {string.Join(", ", holding)}. "
                + "Nocturne needs it to move the stored insulin to the correct time zone. If Glooko does not send it, "
                + $"Nocturne stores the other insulin from {until} UTC.");
            return;
        }

        if (!await MoveInsulinAsync(spans, boluses, injections, cancellationToken))
            HoldInsulin(
                "Insulin from Glooko is not arriving. Nocturne could not move the stored insulin to the correct time "
                + "zone in its database. Nocturne tries again at the next sync.");

        void HoldInsulin(string error)
        {
            context.InsulinHeld = context.InsulinLeftBehind = true;
            if (!InsulinTypes.Any(activeTypes.Contains))
                return;

            // Missing insulin makes IOB too low, so no other failure of the run is named in its place.
            RecordNamedFailure(result, ConnectorSyncReason.GlookoInsulinHeld, error);
            result.Reason = ConnectorSyncReason.GlookoInsulinHeld;
        }
    }

    /// <summary>
    ///     Moves stored insulin in two parts, all types of the last <see cref="GlookoConstants.RecentInsulin"/>
    ///     before anything older, so a run that stops between two types leaves few rows IOB reads on two clocks.
    /// </summary>
    /// <returns>Whether every row was moved.</returns>
    private async Task<bool> MoveInsulinAsync(
        IReadOnlyList<TempBasal> spans, IReadOnlyList<Bolus> boluses, IReadOnlyList<BasalInjection> injections,
        CancellationToken cancellationToken)
    {
        if (Publisher is not { IsAvailable: true } publisher)
            return false;

        var recentFrom = Clock.GetUtcNow().UtcDateTime - GlookoConstants.RecentInsulin;
        return await MovePartAsync(at => at >= recentFrom) && await MovePartAsync(at => at < recentFrom);

        async Task<bool> MovePartAsync(Func<DateTime, bool> covers)
        {
            var spansPart = spans.Where(span => covers(span.StartTimestamp)).ToList();
            var bolusesPart = boluses.Where(bolus => covers(bolus.Timestamp)).ToList();
            var injectionsPart = injections.Where(injection => covers(injection.Timestamp)).ToList();
            return (spansPart.Count == 0
                    || await publisher.Treatments.RedateTempBasalsAsync(spansPart, ConnectorSource, cancellationToken))
                && (bolusesPart.Count == 0
                    || await publisher.Treatments.RedateBolusesAsync(bolusesPart, ConnectorSource, cancellationToken))
                && (injectionsPart.Count == 0
                    || await publisher.Treatments.RedateBasalInjectionsAsync(
                        injectionsPart, ConnectorSource, cancellationToken));
        }
    }

    /// <summary>Whether the run moves stored rows to the times it reads.</summary>
    private bool MovesRows => Recorrecting || MovesStoredRecords;

    /// <summary>
    ///     Moves the stored rows of boluses the run leaves out, in a re-correction whose zones are walked. Any other
    ///     run that moves rows does it in <see cref="MoveStoredInsulinAsync"/>.
    /// </summary>
    /// <returns>Whether every row was moved.</returns>
    private Task<bool> MoveLeftOutBolusesAsync(
        SyncResult result, HashSet<SyncDataType> activeTypes, IReadOnlyList<Bolus> leftOut,
        CancellationToken cancellationToken) =>
        MovesStoredRecords
            ? Task.FromResult(true)
            : MoveRowsAsync(result, activeTypes, SyncDataType.Boluses, leftOut,
                (treatments, rows) => treatments.RedateBolusesAsync(rows, ConnectorSource, cancellationToken));

    /// <summary>
    ///     As <see cref="MoveLeftOutBolusesAsync"/>, for doses of both types whose id holds no amount, so once the rows
    ///     are moved none of these doses is at a wrong time (<see cref="SyncResult.DosesRedated"/>).
    /// </summary>
    private async Task<bool> MoveLeftOutDosesAsync(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes,
        IReadOnlyList<LeftOutDose<BasalInjection>> basals, IReadOnlyList<LeftOutDose<Bolus>> boluses,
        CancellationToken cancellationToken)
    {
        var bolusesMoved = await MoveLeftOutBolusesAsync(result, activeTypes, RowsOf(boluses), cancellationToken);
        var basalsMoved = MovesStoredRecords || await MoveRowsAsync(
            result, activeTypes, SyncDataType.BasalInjections, RowsOf(basals),
            (treatments, rows) => treatments.RedateBasalInjectionsAsync(rows, ConnectorSource, cancellationToken));
        if (Recorrecting && !context.InsulinHeld)
        {
            var keys = (bolusesMoved ? boluses.Select(dose => dose.Key) : [])
                .Concat(basalsMoved ? basals.Select(dose => dose.Key) : []);
            foreach (var key in keys)
                Unread.AddRedated(key);
        }

        return bolusesMoved && basalsMoved;
    }

    private static List<TRow> RowsOf<TRow>(IEnumerable<LeftOutDose<TRow>> doses) => [.. doses.Select(dose => dose.Row)];

    /// <summary>
    ///     Names the V3 boluses of <paramref name="leftOut"/> whose row is stored under the id it was moved by
    ///     (<see cref="UnreadRecordLog.AddRedated"/>). That id holds an amount, so a row it does not find may be stored
    ///     under another one, at its old time.
    /// </summary>
    private async Task NameRedatedAsync(
        GlookoSyncContext context, HashSet<SyncDataType> activeTypes, IReadOnlyList<LeftOutDose<Bolus>> leftOut,
        CancellationToken cancellationToken)
    {
        if (!Recorrecting || context.InsulinHeld || leftOut.Count == 0 || !activeTypes.Contains(SyncDataType.Boluses)
            || Publisher is not { IsAvailable: true } publisher)
            return;

        try
        {
            var stored = await publisher.Treatments.GetStoredBolusesAsync(
                ConnectorSource, [.. leftOut.Select(dose => dose.Row.LegacyId!)], cancellationToken);
            foreach (var dose in leftOut.GroupBy(dose => dose.Key).Where(same => same.All(d => stored.ContainsKey(d.Row.LegacyId!))))
                Unread.AddRedated(dose.Key);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogWarning(
                ex, "[{ConnectorSource}] Could not read which left out boluses were moved; counting them as not moved", ConnectorSource);
        }
    }

    /// <summary>
    ///     Moves stored rows that no publish of the run moves, such as those of records it leaves out.
    /// </summary>
    /// <returns>Whether every row was moved. A failure is recorded as a failed publish of the type.</returns>
    private async Task<bool> MoveRowsAsync<T>(
        SyncResult result, HashSet<SyncDataType> activeTypes, SyncDataType type, IReadOnlyList<T> rows,
        Func<ITreatmentPublisher, IReadOnlyList<T>, Task<bool>> redate)
    {
        if (rows.Count == 0 || !activeTypes.Contains(type))
            return true;
        if (Publisher is { IsAvailable: true } publisher && await redate(publisher.Treatments, rows))
            return true;

        RecordPublishOutcome(result, type, 0, success: false);
        return false;
    }

    /// <summary>
    ///     Moves the stored basals that are still at their general time (<see cref="GlookoTempBasals.GeneralStarts"/>)
    ///     to the pump's clock, since a publish skips a stored basal, and those Glooko replaced to the start of the new
    ///     one. A run that moves rows does it with the others.
    /// </summary>
    /// <returns>Whether every row was moved.</returns>
    private async Task<bool> MoveBasalsToPumpClockAsync(
        SyncResult result, HashSet<SyncDataType> activeTypes, GlookoTempBasals tempBasals, CancellationToken cancellationToken)
    {
        if (MovesRows)
            return true;

        var moved = await MoveRowsAsync(result, activeTypes, SyncDataType.TempBasals,
            [.. tempBasals.Spans.Where(span => tempBasals.GeneralStarts.ContainsKey(span.LegacyId!))],
            (treatments, rows) => treatments.RedateTempBasalsAsync(
                rows, ConnectorSource, cancellationToken, movesFrom: tempBasals.GeneralStarts));
        return moved & await MoveRowsAsync(result, activeTypes, SyncDataType.TempBasals,
            [.. tempBasals.Spans.Where(span => tempBasals.ReplacedIds.Contains(span.LegacyId!))],
            (treatments, rows) => treatments.RedateTempBasalsAsync(
                rows, ConnectorSource, cancellationToken, keepLengthOf: tempBasals.ReplacedIds));
    }

    /// <summary>
    ///     Writes each bolus whose amount Glooko changed, and its carbs, onto the rows they are stored in
    ///     (<see cref="GlookoChangedDoses"/>), before the publish of the answer would insert them again. The row of a
    ///     bolus that Glooko now sends as 0 is deleted, and is stored again when Glooko sends its amount again. When the
    ///     store does not take the change, it removes those records from <paramref name="boluses"/> and
    ///     <paramref name="carbs"/>, so no dose is stored twice, and the next sync tries again.
    /// </summary>
    /// <remarks>
    ///     The carbs go first, while the bolus row still has the old amount that their id follows from. When the store
    ///     then fails on the boluses, the next sync finds the carbs under the new id and changes the bolus alone.
    ///     The carbs change whichever of the two types the run syncs, as they would otherwise be stored again when the
    ///     other type is turned on.
    /// </remarks>
    /// <param name="window">
    ///     The raw times that were asked for, which each complete dose (<see cref="GlookoDose.Complete"/>) is complete
    ///     between, or null when the feed was not read in full.
    /// </param>
    /// <returns>Whether the store took every change. A failure is recorded as a failed publish.</returns>
    private async Task<bool> ReplaceChangedDosesAsync(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes, IReadOnlyList<GlookoDose> answer,
        (DateTime From, DateTime To)? window, List<Bolus> boluses, List<CarbIntake> carbs,
        CancellationToken cancellationToken)
    {
        SyncDataType[] types = [.. new[] { SyncDataType.Boluses, SyncDataType.CarbIntake }.Where(activeTypes.Contains)];
        if (types.Length == 0 || answer.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return true;

        var ids = answer.SelectMany(dose => new[] { dose.Ids.Insulin, dose.Ids.Carbs }).ToHashSet(StringComparer.Ordinal);
        try
        {
            GlookoChangedDoses.DropTakenLegacyIds(boluses, StoredOf(
                await publisher.Treatments.GetStoredBolusesAsync(ConnectorSource, LegacyIdsOf(boluses), cancellationToken)));
            GlookoChangedDoses.DropTakenLegacyIds(carbs, StoredOf(
                await publisher.Treatments.GetStoredCarbIntakesAsync(LegacyIdsOf(carbs), cancellationToken)));
            var writesBoluses = !context.InsulinHeld && activeTypes.Contains(SyncDataType.Boluses);
            var proven = window is not null && answer.Any(dose => dose.Complete);
            var writesCarbs = activeTypes.Contains(SyncDataType.CarbIntake);
            if (!proven && writesBoluses && writesCarbs)
                return true;

            var storedBoluses = new List<Bolus>();
            var storedCarbs = new List<CarbIntake>();
            foreach (var (from, to) in GlookoChangedDoses.StoredRanges(answer, GlookoConstants.SyncChunkSize))
            {
                storedBoluses.AddRange(
                    await publisher.Treatments.GetStoredBolusesAsync(ConnectorSource, from, to, cancellationToken) ?? []);
                storedCarbs.AddRange(
                    await publisher.Treatments.GetStoredCarbIntakesAsync(ConnectorSource, from, to, cancellationToken) ?? []);
            }

            var changed = proven
                ? GlookoChangedDoses.Find(
                    answer, window!.Value, writesBoluses, boluses, carbs, storedBoluses, storedCarbs)
                : new GlookoDoseChanges([], [], []);
            if (!writesBoluses)
                GlookoChangedDoses.LeaveInStoredGroups(carbs, storedCarbs, changed.Carbs);
            if (!writesCarbs)
                GlookoChangedDoses.LeaveInStoredGroups(boluses, storedBoluses, changed.Boluses);
            ids = changed.Boluses.Select(change => GlookoChangedDoses.DoseIdOf(change.Record)!)
                .Concat(changed.Carbs.Select(change => GlookoChangedDoses.DoseIdOf(change.Record)!))
                .ToHashSet(StringComparer.Ordinal);

            context.ReplacedCarbs += await ReplaceChangedAsync(changed.Carbs, context.Config,
                (store, origin) => store.Treatments.ReplaceChangedCarbIntakesAsync(
                    changed.Carbs, ConnectorSource, origin, cancellationToken));
            context.ReplacedBoluses += await ReplaceChangedAsync(changed.Boluses, context.Config,
                (store, origin) => store.Treatments.ReplaceChangedBolusesAsync(
                    changed.Boluses, ConnectorSource, origin, cancellationToken));
            if (changed.NotDelivered.Count > 0)
                context.RemovedBoluses += await publisher.Treatments.DeleteUnchangedBolusesAsync(
                    changed.NotDelivered, ConnectorSource, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "[{ConnectorSource}] Could not change stored boluses to the amounts Glooko now sends", ConnectorSource);
            boluses.RemoveAll(bolus => GlookoChangedDoses.DoseIdOf(bolus) is { } id && ids.Contains(id));
            carbs.RemoveAll(intake => intake.SyncIdentifier is not null && ids.Contains(GlookoChangedDoses.DoseIdOf(intake)!));
            foreach (var type in types)
                RecordPublishOutcome(result, type, 0, success: false);
            return false;
        }
    }

    /// <summary>As <see cref="ReplaceChangedDosesAsync"/>, for the basal doses of a pen.</summary>
    private async Task ReplaceChangedBasalsAsync(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes, IReadOnlyList<GlookoDose> answer,
        (DateTime From, DateTime To) window, List<BasalInjection> basals, CancellationToken cancellationToken)
    {
        if (context.InsulinHeld || !activeTypes.Contains(SyncDataType.BasalInjections) || answer.Count == 0
            || Publisher is not { IsAvailable: true } publisher)
            return;

        var ids = answer.Select(dose => dose.Ids.Insulin).ToHashSet(StringComparer.Ordinal);
        try
        {
            GlookoChangedDoses.DropTakenLegacyIds(basals, StoredOf(
                await publisher.Treatments.GetStoredBasalInjectionsAsync(ConnectorSource, LegacyIdsOf(basals), cancellationToken)));
            var stored = new List<BasalInjection>();
            foreach (var (from, to) in GlookoChangedDoses.StoredRanges(answer, GlookoConstants.SyncChunkSize))
                stored.AddRange(
                    await publisher.Treatments.GetStoredBasalInjectionsAsync(ConnectorSource, from, to, cancellationToken) ?? []);

            var changed = GlookoChangedDoses.FindBasals(answer, window, basals, stored);
            ids = changed.Select(change => GlookoChangedDoses.DoseIdOf(change.Record)!).ToHashSet(StringComparer.Ordinal);
            context.ReplacedBasals += await ReplaceChangedAsync(changed, context.Config,
                (store, origin) => store.Treatments.ReplaceChangedBasalInjectionsAsync(
                    changed, ConnectorSource, origin, cancellationToken));
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "[{ConnectorSource}] Could not change stored pen basals to the amounts Glooko now sends", ConnectorSource);
            basals.RemoveAll(basal => GlookoChangedDoses.DoseIdOf(basal) is { } id && ids.Contains(id));
            RecordPublishOutcome(result, SyncDataType.BasalInjections, 0, success: false);
        }
    }

    private static List<string> LegacyIdsOf(IEnumerable<IV4Record> records) =>
        [.. records.Select(record => record.LegacyId).OfType<string>().Distinct(StringComparer.Ordinal)];

    /// <summary>
    ///     The rows of <paramref name="held"/> that this source stored. A row another source holds under the id is a copy of
    ///     the very record, which must not be stored beside it.
    /// </summary>
    private List<T> StoredOf<T>(IReadOnlyDictionary<string, T>? held) where T : IV4Record =>
        [.. (held?.Values ?? []).Where(row => row.DataSource == ConnectorSource)];

    /// <summary>
    ///     Runs <paramref name="publish"/> unless the chunk holds its insulin back, which
    ///     <see cref="MoveStoredInsulinAsync"/> has recorded as the run's failure.
    /// </summary>
    private static async Task<bool> PublishInsulinAsync(GlookoSyncContext context, Func<Task<bool>> publish) =>
        !context.InsulinHeld && await publish();

    /// <summary>
    ///     Publishes temp basals with the reader of their raw start, so a span stored under an earlier time zone
    ///     history is not taken for one Glooko removed. A re-correction keeps the route's publish, which moves
    ///     the stored spans and deletes none. So does a batch that may hold less than Glooko has in its window
    ///     (<see cref="KeepsEveryStoredSpan"/>). A span Glooko sent from outside the window is stored by a
    ///     publish of its own that deletes none, so it never widens the range the batch counts as read.
    /// </summary>
    private async Task<bool> PublishTempBasalsAsync(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes, GlookoTempBasals tempBasals,
        GlookoBasalRead basalRead, CancellationToken cancellationToken)
    {
        var published = await PublishInsulinAsync(context, () => PublishFeedsAsync(
            context, result, activeTypes, tempBasals.Spans, span => span.StartTimestamp, cancellationToken, BasalFeeds,
            Recorrecting
                ? null
                : async (publisher, spans, source, origin, token) =>
                {
                    var corrected = await CorrectTempBasalsAsync(
                        publisher, spans.Where(span => IsCertain(context, span, basalRead)), origin, token);
                    var asked = spans.ToLookup(span => basalRead.Window is not { } window
                        || GlookoTempBasalId.PositionOf(span.LegacyId!) is { At: var at }
                        && at >= window.From.Ticks && at <= window.To.Ticks);
                    var deletes = !KeepsEveryStoredSpan(context, tempBasals, basalRead, asked[true].Any());
                    var landed = await PublishAsync(asked[true], deletes);
                    return await PublishAsync(asked[false], reconcile: false) && landed && corrected;

                    async Task<bool> PublishAsync(IEnumerable<TempBasal> part, bool reconcile) =>
                        !part.Any() || await publisher.Treatments.PublishTempBasalsAsync(
                            part, source, origin, token, kept: tempBasals.LeftOutIds, reconcile: reconcile,
                            positionOf: GlookoTempBasalId.PositionOf);
                }));

        if (published && Recorrecting)
            foreach (var key in tempBasals.UnreadSpanKeys)
                Unread.AddRedated(key);
        return published;
    }

    /// <summary>
    ///     Whether the rate and the length of <paramref name="span"/> can go onto the row stored under its id. Nothing
    ///     shows whether Glooko cuts a basal off at the end of what was asked for, so one that comes within a minute of
    ///     it can be longer: the end is a time of the clock, and Glooko sends whole seconds.
    ///     A span of an hour that came twice can have the id of the one an hour before it when its feed was not read in
    ///     full (<see cref="GlookoRepeatedHour"/>).
    /// </summary>
    private static bool IsCertain(GlookoSyncContext context, TempBasal span, GlookoBasalRead basalRead)
    {
        if (GlookoTempBasalId.PositionOf(span.LegacyId!) is not { At: var at })
            return false;

        // The id holds the general time, and nothing shows by which clock Glooko cuts off.
        var clock = context.TimeMapper.ToGlookoTime(span.StartTimestamp);
        var end = Math.Max(at, clock.Ticks) + ((span.EndTimestamp - span.StartTimestamp)?.Ticks ?? 0);
        return (basalRead.Window is not { } window || end < window.To.Ticks - TimeSpan.TicksPerMinute)
            && (basalRead.ShortFeeds.Count == 0 || !context.TimeMapper.BasalCameTwice(new DateTime(at), clock));
    }

    /// <summary>
    ///     Whether the batch may hold less than Glooko has in its window, so that a stored span absent from it may
    ///     still be at Glooko. Logs why: a missing V3 series once per sync as a warning, any other reason once per
    ///     publish that has a span inside the window, since only that part could delete.
    /// </summary>
    private bool KeepsEveryStoredSpan(
        GlookoSyncContext context, GlookoTempBasals tempBasals, GlookoBasalRead basalRead, bool reconcilesAny)
    {
        var newlyMissing = basalRead.MissingSeries.Where(context.MissingSeriesWarned.Add).ToList();
        if (newlyMissing.Count > 0)
            _logger.LogWarning(
                "[{ConnectorSource}] The Glooko graph answer is missing the series {MissingSeries}, so temp basals "
                + "Glooko removes stay stored until they come back",
                ConnectorSource, string.Join(", ", newlyMissing));

        List<string> reasons = [];
        if (basalRead.Window is null)
            reasons.Add("an incremental pass reads only the records changed since its cursors");
        if (basalRead.ShortFeeds.Count > 0)
            reasons.Add($"not read to the end: {string.Join(", ", basalRead.ShortFeeds)}");
        if (tempBasals.SkippedRecords > 0)
            reasons.Add($"basal records the mapper could not read: {tempBasals.SkippedRecords}");
        if (reasons.Count > 0 && reconcilesAny)
            _logger.LogInformation(
                "[{ConnectorSource}] The temp basal publish deletes no stored span: {Reason}",
                ConnectorSource, string.Join("; ", reasons));

        return reasons.Count > 0 || basalRead.MissingSeries.Count > 0;
    }

    /// <summary>
    ///     Fetches from V3 graph/data and histories endpoints, maps each record type, and publishes inline.
    /// </summary>
    private async Task<bool> FetchAndMapViaV3Async(
        GlookoSyncContext context,
        DateTime fromDate,
        DateTime toDate,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        var config = context.Config;

        // Read wider than the window, so that each record in the window comes with everything it is compared with. What
        // lies in the margin belongs to another window.
        var (readFrom, readTo) = (fromDate - GlookoGraphCarbs.Margin, toDate + GlookoGraphCarbs.Margin);

        _logger.LogInformation("[{ConnectorSource}] Fetching data from v3 API...", ConnectorSource);

        var v3Data = await FetchV3GraphDataAsync(context, readFrom, readTo);
        if (v3Data == null) return false;
        CheckRepeatedHour(context.RepeatedHourCheck, v3Data);

        // Histories carry the meals. Without them the carbs of the graph are not stored either: the next run that reads
        // them stores the same meal under an id of its own. The run reports carbs and food entries as unfetched.
        var v3Histories = await FetchV3HistoriesAsync(context, readFrom, readTo);
        if (v3Histories is null)
            RecordFetchFailure(result, SyncDataType.CarbIntake, activeTypes);
        context.ClockCheck.Add(
            "history meal timestamp", v3Histories?.Histories?.Where(entry => entry is { Type: "meals", Item: not null }),
            entry => entry.Item!.Timestamp, entry => [entry, entry.Item!]);

        if (config.V3IncludeCgmBackfill)
        {
            var cgm = context.SensorGlucoseMapper.TransformV3ToSensorGlucose(v3Data, context.MeterUnits);
            if (cgm.WithoutUnit > 0 && activeTypes.Contains(SyncDataType.Glucose))
                RecordNamedFailure(result, ConnectorSyncReason.GlookoGlucoseUnitUnknown,
                    "Glooko did not give the glucose unit of the account, and the CGM readings do not show it, "
                    + "so Nocturne did not store them.");
            await PublishSensorGlucoseAsync(context, cgm.Readings, result, activeTypes, cancellationToken);
        }

        var bgChecks = context.SensorGlucoseMapper.TransformV3ToBGChecks(v3Data, context.MeterUnits).ToList();
        await PublishRecordTypeAsync(result, activeTypes,
            bgChecks, config, cancellationToken);

        var (v3Boluses, v3BolusCarbIntakes, _) = context.V4TreatmentMapper.MapV3Boluses(v3Data);
        if (activeTypes.Contains(SyncDataType.Boluses))
        {
            Unread.Take(UnreadRecordKind.Insulin, context.V4TreatmentMapper.DoseRecords(v3Data));
            context.V3BolusDoses.AddRange(GlookoV4TreatmentMapper.V3BolusDoses(v3Data));
        }

        // Carbs: bolus wizard + history meals (preferred) or carbAll (fallback). A point of the graph that can be other
        // carbs drawn again is left out and counted, but for one that is a meal.
        var historyMeals = v3Histories is null ? [] : context.V4TreatmentMapper.MapV3HistoryMeals(v3Histories, v3Data);
        var graphPoints = v3Histories is null ? [] : context.V4TreatmentMapper.MapV3CarbAll(v3Data);
        var (windowFrom, windowTo) =
            (context.TimeMapper.GetCorrectedGlookoTime(fromDate), context.TimeMapper.GetCorrectedGlookoTime(toDate));
        var mealBoluses = GlookoMealBoluses.Pair(
            [.. historyMeals.Select(meal => meal.Carbs)], v3BolusCarbIntakes, windowFrom, windowTo);
        var bolusesOfMeals = mealBoluses.BolusOfMeal.Values.ToHashSet();
        var graphCarbs = GlookoGraphCarbs.Sort(
            graphPoints, [.. historyMeals.Select(meal => meal.Carbs)],
            [.. v3BolusCarbIntakes.Where(carbs => !bolusesOfMeals.Contains(carbs.LegacyId!))], windowFrom, windowTo);
        // Without all the boluses, a point can be the carbs of one that is not in the answer.
        var everyBolusSeries = v3Data.Series is { DeliveredBolus: not null, AutomaticBolus: not null, InjectionBolus: not null };
        var graphStored = everyBolusSeries && historyMeals.All(meal => mealBoluses.InTheMargin.Contains(meal.Carbs.LegacyId!));
        List<CarbIntake> allCarbs =
        [
            .. v3BolusCarbIntakes,
            .. historyMeals.Select(meal => meal.Carbs),
            .. graphStored ? await WithoutStoredAppCarbsAsync(context.Config, graphCarbs.Alone, activeTypes, windowFrom, windowTo, cancellationToken) : [],
        ];
        if (v3Histories is not null && activeTypes.Contains(SyncDataType.CarbIntake))
            TakeMeals(context.V4TreatmentMapper.MealRecords(v3Histories, v3Data, storesFoods: activeTypes.Contains(SyncDataType.Food)));

        // Pen injections: gkInsulinBasal → BasalInjection, gkInsulinBolus → Bolus.
        var (manualBasalInjections, manualBoluses) = context.V4TreatmentMapper.MapV3ManualInsulin(v3Data);
        TakeDoses(activeTypes, SyncDataType.BasalInjections,
            context.V4TreatmentMapper.DoseRecords("gkInsulinBasal", v3Data.Series?.GkInsulinBasal), "pen basals");
        TakeDoses(activeTypes, SyncDataType.Boluses,
            context.V4TreatmentMapper.DoseRecords("gkInsulinBolus", v3Data.Series?.GkInsulinBolus), "pen boluses");
        var tempBasals = context.TempBasalMapper.TransformV3ToTempBasals(v3Data);
        var missingBasalSeries = MissingBasalSeries(v3Data);
        var leftOutBoluses = MovesRows ? context.V4TreatmentMapper.LeftOutRows(v3Data) : [];

        await MoveStoredInsulinAsync(
            context, result, activeTypes,
            [.. missingBasalSeries.Select(series => new InsulinFeed(series, series, [SyncDataType.TempBasals]))],
            tempBasals.Spans, [.. v3Boluses, .. manualBoluses, .. RowsOf(leftOutBoluses)], manualBasalInjections,
            cancellationToken);
        if (await MoveLeftOutBolusesAsync(result, activeTypes, RowsOf(leftOutBoluses), cancellationToken))
            await NameRedatedAsync(context, activeTypes, leftOutBoluses, cancellationToken);

        List<Bolus> boluses = [.. v3Boluses, .. manualBoluses];
        await ReplaceChangedDosesAsync(
            context, result, activeTypes, context.V4TreatmentMapper.Doses(v3Data), (readFrom, readTo),
            boluses, allCarbs, cancellationToken);
        await ReplaceChangedBasalsAsync(
            context, result, activeTypes, context.V4TreatmentMapper.BasalDoses(v3Data), (readFrom, readTo),
            manualBasalInjections, cancellationToken);

        await PublishInsulinAsync(context,
            () => PublishRecordTypeAsync(result, activeTypes, boluses, config, cancellationToken));

        var mealsWithBolus = mealBoluses.BolusOfMeal.Keys.ToHashSet(StringComparer.Ordinal);
        mealBoluses = await FollowStoredAsync(
            result, activeTypes, mealBoluses, allCarbs, windowFrom, windowTo, cancellationToken);
        var linksRead = historyMeals.Count == 0 || !activeTypes.Contains(SyncDataType.CarbIntake)
            || await LeaveOutLinkedFoodsAsync(
                allCarbs, context.V4TreatmentMapper.MapV3HistoryMealsToConnectorEntries(v3Histories!, graphData: v3Data),
                result, cancellationToken, PlacesOf(historyMeals, mealBoluses));
        await PublishMealCarbsAsync(context, result, activeTypes, allCarbs, historyMeals, mealBoluses, graphPoints, cancellationToken);
        var foodsReturned = await ReturnFoodsAsync(config, result, activeTypes, cancellationToken);

        await PublishInsulinAsync(context,
            () => PublishRecordTypeAsync(result, activeTypes, manualBasalInjections, config, cancellationToken));

        // After the carbs above, so a carb intake this batch inserts is stored when its foods are attributed.
        if (v3Histories is null)
        {
            RecordFetchFailure(result, SyncDataType.Food, activeTypes);
        }
        else
        {
            CountFoods(context, v3Histories);
            GlookoFood[]? v2Foods = null;
            if (activeTypes.Contains(SyncDataType.Food) && GlookoV4TreatmentMapper.HasFoods(v3Histories))
            {
                // V2 foods only enrich the entries with externalId/brand, so a failure here is
                // sticky rather than fatal: the entries below still publish without that metadata.
                v2Foods = await FetchV2FoodsAsync(context, readFrom, readTo, activeTypes, result);
            }

            var foodEntryImports = context.V4TreatmentMapper.MapV3HistoryMealsToConnectorEntries(v3Histories, v2Foods, v3Data);
            var storedCarbs = allCarbs.Select(intake => intake.LegacyId).ToHashSet(StringComparer.Ordinal);
            foreach (var import in foodEntryImports)
                import.Entry.BringsItsCarbs = activeTypes.Contains(SyncDataType.CarbIntake)
                    && import.CarbIntakeLegacyId is { } mealId
                    && (!linksRead || storedCarbs.Contains(mealId) || mealsWithBolus.Contains(mealId));

            var foodEntries = await PublishFoodEntriesAsync(
                foodEntryImports, config, result, activeTypes, cancellationToken);
            if (foodsReturned)
                await AttributeFoodEntriesAsync(foodEntryImports, foodEntries ?? [], cancellationToken, mealBoluses.BolusOfMeal);
        }

        var stateSpans = context.StateSpanMapper.TransformV3ToStateSpans(v3Data);
        var pumpModes = context.StateSpanMapper.TransformV3PumpModeToStateSpans(v3Data);
        stateSpans.AddRange(pumpModes);
        stateSpans.SkippedRecords += pumpModes.SkippedRecords;
        var modesLanded = await PublishRecordTypeAsync(result, activeTypes, stateSpans, config, cancellationToken);
        await PublishRecordTypeAsync(result, activeTypes,
            context.StateSpanMapper.TransformV3ToProfileActivations(v3Data),
            config, cancellationToken, "profile changes");

        TakeTempBasals(activeTypes, tempBasals);
        if (await PublishTempBasalsAsync(context, result, activeTypes, tempBasals,
                new GlookoBasalRead((readFrom, readTo), [], missingBasalSeries), cancellationToken))
            await RemoveUnrepeatedBasalsAsync(context, activeTypes, tempBasals, cancellationToken);
        if (modesLanded)
            await RemoveUnrepeatedModesAsync(activeTypes, stateSpans, cancellationToken);

        // Device events and system events share one ItemsSynced entry: system events count under DeviceEvents.
        await PublishRecordTypeAsync(result, activeTypes,
            context.V4TreatmentMapper.MapV3DeviceEvents(v3Data),
            config, cancellationToken);

        await PublishRecordTypeAsync(result, activeTypes,
            context.SystemEventMapper.TransformV3ToSystemEvents(v3Data),
            config, cancellationToken);

        // Last, so a store that cannot be read for a count does not hold back what the window holds.
        if (activeTypes.Contains(SyncDataType.CarbIntake))
            await CountGraphCarbsAsync(result, graphCarbs, aloneStored: graphStored, cancellationToken);

        return true;
    }

    /// <summary>
    ///     Publishes the carbs of a V3 window, with each history meal settled against the point of the graph it can be
    ///     stored as (<see cref="MealCarbs"/>): a run that found no meals stored the graph, and the two have different ids.
    /// </summary>
    /// <remarks>
    ///     The meal takes the place of the point, so a later change of the meal at Glooko still finds it by its guid. A
    ///     run that moves stored rows moves those of every graph point, also of one it leaves out: a person can have
    ///     changed it, or an earlier run stored it.
    /// </remarks>
    private Task<bool> PublishMealCarbsAsync(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes, List<CarbIntake> carbs,
        IReadOnlyList<(CarbIntake Carbs, string GraphLegacyId)> meals, GlookoMealBoluses mealBoluses,
        IReadOnlyList<CarbIntake> graphPoints,
        CancellationToken cancellationToken)
    {
        List<CarbIntake> ofWindow = [.. carbs.Where(record => !mealBoluses.InTheMargin.Contains(GlookoMealBoluses.KeyOf(record)))];
        List<MealEntry> entries =
        [
            .. meals.Where(meal => !mealBoluses.InTheMargin.Contains(meal.Carbs.LegacyId!)).DistinctBy(meal => meal.Carbs.LegacyId).Select(meal => new MealEntry(
                meal.Carbs.LegacyId!, meal.Carbs.Carbs, Deleted: false,
                [
                    new MealBolus(meal.GraphLegacyId, NamesCarbs: false, Deleted: false, GivesWay: true),
                    .. mealBoluses.BolusOfMeal.TryGetValue(meal.Carbs.LegacyId!, out var bolus)
                        ? [new MealBolus(bolus, NamesCarbs: true, Deleted: false, TakesOver: true)] : Array.Empty<MealBolus>(),
                ])),
        ];
        return PublishRecordTypeAsync(result, activeTypes, ofWindow, context.Config, cancellationToken,
            publish: async (publisher, given, source, origin, token) =>
                (!MovesRows || await publisher.Treatments.RedateCarbIntakesAsync([.. carbs, .. graphPoints], source, token))
                && await publisher.Treatments.PublishMealCarbsAsync(given, entries, source, origin, token));
    }

    /// <summary>
    ///     <see cref="GlookoMealBoluses.FollowStored"/> with the stored carbs of the window. When they cannot be read, the
    ///     pairs wait for the next sync, and the insulin of the window does not.
    /// </summary>
    private async Task<GlookoMealBoluses> FollowStoredAsync(
        SyncResult result, HashSet<SyncDataType> activeTypes, GlookoMealBoluses mealBoluses, List<CarbIntake> carbs,
        DateTime windowFrom, DateTime windowTo, CancellationToken cancellationToken)
    {
        if (mealBoluses.BolusOfMeal.Count == 0 || !activeTypes.Contains(SyncDataType.CarbIntake)
            || Publisher is not { IsAvailable: true } publisher)
            return mealBoluses;

        try
        {
            return mealBoluses.FollowStored(carbs, await publisher.Treatments.GetStoredCarbIntakesAsync(
                ConnectorSource, windowFrom - GlookoChangedDoses.Reach, windowTo + GlookoChangedDoses.Reach, cancellationToken) ?? []);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "[{ConnectorSource}] Could not read the stored carbs of boluses with a meal", ConnectorSource);
            RecordPublishOutcome(result, SyncDataType.CarbIntake, 0, success: false);
            return mealBoluses.TakeOut(carbs);
        }
    }

    private static ILookup<string, string> PlacesOf(
        IReadOnlyList<(CarbIntake Carbs, string GraphLegacyId)> meals, GlookoMealBoluses mealBoluses) =>
        meals.Select(meal => (Meal: meal.Carbs.LegacyId!, Place: meal.GraphLegacyId))
            .Concat(mealBoluses.BolusOfMeal.Select(pair => (Meal: pair.Key, Place: pair.Value)))
            .ToLookup(place => place.Meal, place => place.Place, StringComparer.Ordinal);

    /// <summary>
    ///     The points of <paramref name="points"/> that are not carbs logged in the app which SSV2 stored, and which a change
    ///     to V3 left (<see cref="GlookoModeKinds"/>). The graph draws those again, under an id of its own.
    /// </summary>
    private async Task<IReadOnlyList<CarbIntake>> WithoutStoredAppCarbsAsync(
        GlookoConnectorConfiguration config, IReadOnlyList<CarbIntake> points, HashSet<SyncDataType> activeTypes,
        DateTime from, DateTime to, CancellationToken cancellationToken)
    {
        if (points.Count == 0 || config.ReadState?.NotBefore is null || !activeTypes.Contains(SyncDataType.CarbIntake)
            || Publisher is not { IsAvailable: true } publisher)
            return points;

        var logged = (await publisher.Treatments.GetStoredCarbIntakesAsync(ConnectorSource, from, to, cancellationToken) ?? [])
            .Where(GlookoV4TreatmentMapper.IsOfApp)
            .Select(carbs => (carbs.Timestamp.Ticks / TimeSpan.TicksPerSecond, carbs.Carbs))
            .ToHashSet();
        return logged.Count == 0
            ? points
            : [.. points.Where(point => !logged.Contains((point.Timestamp.Ticks / TimeSpan.TicksPerSecond, point.Carbs)))];
    }

    /// <summary>
    ///     Counts the graph carbs a window leaves out and that no earlier run stored, and logs as counts only what all of
    ///     them were taken for.
    /// </summary>
    private async Task CountGraphCarbsAsync(
        SyncResult result, GlookoGraphCarbs graph, bool aloneStored, CancellationToken cancellationToken)
    {
        List<string> ids =
        [
            .. graph.OfBoluses.Concat(aloneStored ? [] : graph.Alone).Select(point => point.LegacyId!),
        ];
        var stored = ids.Count > 0 && Publisher is { IsAvailable: true } publisher
            ? await publisher.Treatments.GetStoredCarbIntakesAsync(ids, cancellationToken)
            : new Dictionary<string, CarbIntake>();
        var leftOut = ids.Count(id => !stored.ContainsKey(id));
        result.CarbsLeftOut += leftOut;
        _logger.LogInformation(
            "[{ConnectorSource}] Of the carb points of the graph, {OfMeals} are a meal, {OfBoluses} are the carbs of a bolus "
            + "and {Alone} are neither. {LeftOut} were left out and are not stored",
            ConnectorSource, graph.OfMeals.Count, graph.OfBoluses.Count, graph.Alone.Count, leftOut);
    }

    /// <summary>
    ///     The series the temp basals come from that the graph answer left out. Glooko sends a series that has
    ///     no points as an empty one, so a missing one was not read.
    /// </summary>
    private static List<string> MissingBasalSeries(GlookoV3GraphResponse graph) =>
    [
        .. new (string Name, object? Points)[]
            {
                ("scheduledBasal", graph.Series?.ScheduledBasal),
                ("temporaryBasal", graph.Series?.TemporaryBasal),
                ("suspendBasal", graph.Series?.SuspendBasal),
                ("lgsPlgs", graph.Series?.LgsPlgs),
            }
            .Where(series => series.Points is null)
            .Select(series => series.Name),
    ];

    /// <summary>
    ///     Logs in one line how the doses of each v3 bolus series were read, as counts only, and as a warning when a
    ///     delivered amount was missing. It shows a pump that never sends one, and what the graph value holds.
    /// </summary>
    private void LogV3Doses(GlookoSyncContext context)
    {
        if (context.V3BolusDoses.Count == 0)
            return;

        var series = context.V3BolusDoses.GroupBy(s => s.Series).Select(chunks => chunks.Aggregate((a, b) => a + b)).ToList();
        _logger.Log(
            series.All(s => s is { WithoutDelivered: 0, Unknown: 0 }) ? LogLevel.Information : LogLevel.Warning,
            "[{ConnectorSource}] The amounts of the v3 boluses Glooko sent: {Series}",
            ConnectorSource,
            string.Join("; ", series.Select(s =>
                $"{s.Series}: {s.Boluses} boluses, {s.WithoutDelivered} with no deliveredUnits "
                + $"({s.WithProgrammed} of them with programmedUnits, {s.TookGraphValue} read from y), "
                + $"{s.Unknown} left out, y agrees with only deliveredUnits in {s.GraphIsDelivered} "
                + $"and with only programmedUnits in {s.GraphIsProgrammed}")));
    }

    private void TakeDoses(
        HashSet<SyncDataType> activeTypes, SyncDataType type, IReadOnlyList<FeedRecord> served, string doses)
    {
        if (activeTypes.Contains(type) && Unread.Take(UnreadRecordKind.Insulin, served) is > 0 and var count)
            _logger.LogWarning(
                "[{ConnectorSource}] Left out {Count} {Doses} with no known amount or time", ConnectorSource, count, doses);
    }

    private void TakeMeals(IReadOnlyList<FeedRecord> served)
    {
        if (Unread.Take(UnreadRecordKind.Record, served) is > 0 and var count)
            _logger.LogWarning(
                "[{ConnectorSource}] Left out {Count} meals with no known carbs or time", ConnectorSource, count);
    }

    /// <summary>
    ///     Logs how many stored rows the pass changed or removed because Glooko changed the amount of their bolus.
    ///     It holds counts only.
    /// </summary>
    private void LogReplacedDoses(GlookoSyncContext context)
    {
        if (context.RemovedBoluses > 0)
            _logger.LogInformation(
                "[{ConnectorSource}] Glooko now says that {Count} stored boluses delivered nothing. They are removed",
                ConnectorSource, context.RemovedBoluses);
        if (context.ReplacedBasals > 0)
            _logger.LogInformation(
                "[{ConnectorSource}] Glooko changed the amount of {Count} stored pen basals. Their rows are changed in place",
                ConnectorSource, context.ReplacedBasals);
        if (context.ReplacedBoluses == 0 && context.ReplacedCarbs == 0)
            return;

        _logger.LogInformation(
            "[{ConnectorSource}] Glooko changed the amount of stored boluses. Rows changed in place: {Boluses} boluses "
            + "and {Carbs} carb intakes",
            ConnectorSource, context.ReplacedBoluses, context.ReplacedCarbs);
    }

    private void TakeTempBasals(HashSet<SyncDataType> activeTypes, GlookoTempBasals tempBasals)
    {
        if (activeTypes.Contains(SyncDataType.TempBasals)
            && Unread.Take(UnreadRecordKind.Insulin, tempBasals.Records) is > 0 and var count)
            _logger.LogWarning(
                "[{ConnectorSource}] {Count} basal records have no rate or time that can be read", ConnectorSource, count);
    }

    private void TakeFoods(IReadOnlyList<FeedRecord> served)
    {
        if (Unread.Take(UnreadRecordKind.Record, served) is > 0 and var count)
            _logger.LogWarning("[{ConnectorSource}] Left out {Count} foods with no time that can be read", ConnectorSource, count);
    }

    /// <summary>
    ///     Takes out of <paramref name="carbs"/> the intake of each food that a person linked to another carb
    ///     intake while its carbs were unknown: that intake counts the food already, and a second one would count
    ///     it twice, also for a loop. When the links cannot be read, the intakes of all foods wait for the next sync.
    /// </summary>
    /// <remarks>
    ///     The intake of a meal is one total, so it goes only when every food of the meal is linked elsewhere. A food
    ///     with no guid waits when any of its twins is linked, until Glooko sends it again: carbs that
    ///     are missing for a time are safer than carbs counted twice.
    /// </remarks>
    /// <param name="places">The other legacy ids that can hold the carbs of a meal, by that of the meal.</param>
    /// <returns>Whether the links were read.</returns>
    private async Task<bool> LeaveOutLinkedFoodsAsync(
        List<CarbIntake> carbs,
        List<GlookoFoodEntryImport> foods,
        SyncResult result,
        CancellationToken cancellationToken,
        ILookup<string, string>? places = null)
    {
        var ofFoods = foods.Where(food => food.CarbIntakeLegacyId is not null).ToList();
        if (ofFoods.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return true;

        try
        {
            var linked = await publisher.Metadata.GetLinkedCarbIntakesAsync(
                [.. ofFoods.SelectMany(food => food.Entry.UnmeasuredEntryIds.Append(food.Entry.ExternalEntryId)).Distinct(StringComparer.Ordinal)],
                ConnectorSource, cancellationToken);
            var elsewhere = ofFoods
                .GroupBy(food => food.CarbIntakeLegacyId)
                .Where(intake => intake.All(food => food.Entry.UnmeasuredEntryIds.Append(food.Entry.ExternalEntryId)
                    .Any(id => linked.TryGetValue(id, out var legacyId) && legacyId != food.CarbIntakeLegacyId
                        && (legacyId is null || places?[food.CarbIntakeLegacyId!].Contains(legacyId) != true))))
                .Select(intake => intake.Key)
                .ToHashSet();
            carbs.RemoveAll(intake => elsewhere.Contains(intake.LegacyId));
            return true;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Failed to read which foods are linked to a carb intake, so {Count} are not stored as carbs",
                ConnectorSource, ofFoods.Count);
            var waiting = ofFoods.Select(food => food.CarbIntakeLegacyId).ToHashSet();
            carbs.RemoveAll(intake => waiting.Contains(intake.LegacyId));
            RecordPublishOutcome(result, SyncDataType.CarbIntake, 0, success: false);
            return false;
        }
    }

    private static void CountFoods(GlookoSyncContext context, GlookoBatchData batchData)
    {
        var foods = (batchData.Foods ?? []).OfType<GlookoFood>().Where(food => food.SoftDeleted != true).ToList();
        context.FoodCounts.Foods += foods.Count;
        context.FoodCounts.FoodsWithoutId += foods.Count(food => string.IsNullOrEmpty(food.Guid));
    }

    private static void CountFoods(GlookoSyncContext context, GlookoV3HistoriesResponse histories)
    {
        var meals = GlookoV4TreatmentMapper.ExtractMeals(histories).Where(meal => meal.SoftDeleted != true).ToList();
        var foods = meals.SelectMany(meal => meal.Foods ?? []).OfType<GlookoV3HistoryFood>()
            .Where(food => food.SoftDeleted != true).ToList();
        context.FoodCounts.Meals += meals.Count;
        context.FoodCounts.MealsWithoutId += meals.Count(meal => string.IsNullOrEmpty(meal.Guid));
        context.FoodCounts.Foods += foods.Count;
        context.FoodCounts.FoodsWithoutId += foods.Count(food => string.IsNullOrEmpty(food.Guid));
    }

    private void LogFoods(GlookoSyncContext context, SyncResult result) =>
        _logger.LogInformation(
            "[{ConnectorSource}] Read {Foods} foods, {FoodsWithoutId} without an id, and {Meals} meals, {MealsWithoutId} "
            + "without an id. {SameName} foods were taken as a stored food with the same name, and {LeftOut} were left out",
            ConnectorSource, context.FoodCounts.Foods, context.FoodCounts.FoodsWithoutId, context.FoodCounts.Meals,
            context.FoodCounts.MealsWithoutId, context.FoodCounts.SameName, result.FoodsNotToldApart);

    /// <summary>
    ///     Settles under which ids the foods without a guid are stored (<see cref="GlookoFoodNumbers"/>). When the store
    ///     cannot say what it has, it takes the foods out of the batch, so none is stored over another one, and the next
    ///     sync reads them again.
    /// </summary>
    /// <param name="holdsAll">Whether the answer holds every food of each time in it.</param>
    /// <returns>Whether the foods can be stored. A failure is recorded as a failed publish.</returns>
    private async Task<bool> NumberFoodsAsync(
        GlookoSyncContext context, GlookoBatchData batchData, bool holdsAll, HashSet<SyncDataType> activeTypes,
        SyncResult result, CancellationToken cancellationToken)
    {
        SyncDataType[] types = [.. new[] { SyncDataType.CarbIntake, SyncDataType.Food }.Where(activeTypes.Contains)];
        if (types.Length == 0
            || context.V4TreatmentMapper.FoodsWithoutGuid(batchData) is not { Count: > 0 } groups
            || Publisher is not { IsAvailable: true } publisher)
            return true;

        try
        {
            var names = await publisher.Metadata.GetMealNamesAsStoredAsync(
                [.. groups.SelectMany(group => group.Foods.Concat(group.Deleted).Select(food => food.Name)).Distinct(StringComparer.Ordinal)],
                cancellationToken);
            var stored = await StoredFoodsAsync(publisher, groups, cancellationToken);
            var numbers = new GlookoFoodNumbers();
            for (var i = 0; i < groups.Count; i++)
                numbers.Settle(
                    groups[i] with { Foods = AsStored(groups[i].Foods), Deleted = AsStored(groups[i].Deleted) },
                    stored[i], holdsAll, storesCarbs: activeTypes.Contains(SyncDataType.CarbIntake));

            batchData.FoodNumbers = numbers;
            context.FoodCounts.SameName += numbers.SameName;
            result.FoodsNotToldApart += numbers.LeftOut;
            return true;

            List<(GlookoFood Food, string Name)> AsStored(IReadOnlyList<(GlookoFood Food, string Name)> foods) =>
                [.. foods.Select(food => (food.Food, names[food.Name].Trim()))];
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "[{ConnectorSource}] Could not read which foods are stored, so none is stored", ConnectorSource);
            batchData.Foods = null;
            foreach (var type in types)
                RecordPublishOutcome(result, type, 0, success: false);
            return false;
        }
    }

    /// <summary>What is stored for each of <paramref name="groups"/>, up to its <see cref="GlookoFoodGroup.FreeNumbers"/>.</summary>
    private async Task<IReadOnlyList<IReadOnlyDictionary<int, GlookoStoredFood>>> StoredFoodsAsync(
        IConnectorPublisher publisher, IReadOnlyList<GlookoFoodGroup> groups, CancellationToken cancellationToken)
    {
        var stored = groups.Select(_ => new Dictionary<int, GlookoStoredFood>()).ToList();
        var asked = new int[groups.Count];
        for (var open = Enumerable.Range(0, groups.Count).ToList(); open.Count > 0;)
        {
            var numbers = open.SelectMany(i => Enumerable.Range(asked[i], groups[i].FreeNumbers + 1)
                .Select(number => (Group: i, Number: number))).ToList();
            var entries = await publisher.Metadata.GetTakenFoodEntryIdsAsync(
                ConnectorSource, [.. numbers.Select(n => groups[n.Group].EntryId(n.Number))], cancellationToken);
            var carbs = await publisher.Treatments.GetHeldCarbIntakeIdsAsync(
                [.. numbers.Select(n => groups[n.Group].CarbIntakeId(n.Number))], cancellationToken);

            foreach (var (i, number) in numbers)
            {
                asked[i] = number + 1;
                var carbId = groups[i].CarbIntakeId(number);
                var hasEntry = entries.TryGetValue(groups[i].EntryId(number), out var name);
                if (hasEntry || carbs.Held.Contains(carbId))
                    stored[i][number] = new GlookoStoredFood(
                        name, carbs.Held.Contains(carbId), carbs.DeletedByUser.Contains(carbId));
            }

            open.RemoveAll(i => asked[i] - stored[i].Count >= groups[i].FreeNumbers);
        }

        return stored;
    }

    /// <summary>Publishes food catalog entries.</summary>
    /// <returns>
    ///     The entries as they are stored, none when there was nothing to import, or null when the import did not reach
    ///     the tenant.
    /// </returns>
    private async Task<IReadOnlyList<ConnectorFoodEntry>?> PublishFoodEntriesAsync(
        List<GlookoFoodEntryImport> foodEntryImports,
        GlookoConnectorConfiguration config,
        SyncResult result,
        HashSet<SyncDataType> activeTypes,
        CancellationToken cancellationToken)
    {
        if (!activeTypes.Contains(SyncDataType.Food))
            return [];

        foodEntryImports = foodEntryImports.FindAll(import => Stores(config, import.Entry));
        if (foodEntryImports.Count == 0)
        {
            RecordPublishOutcome(result, SyncDataType.Food, 0, success: true);
            return [];
        }

        // The publisher returns null only from its own catch (or the route found it unavailable); an
        // import that reached the catalog returns a list, empty when nothing was accepted.
        var importedEntries = await PublishByRouteForResultAsync<ConnectorFoodEntryImport, IReadOnlyList<ConnectorFoodEntry>>(
            [.. foodEntryImports.Select(i => i.Entry)], config, cancellationToken);

        RecordPublishOutcome(result, SyncDataType.Food, foodEntryImports.Count, importedEntries is not null);
        return importedEntries;
    }

    /// <summary>
    ///     Gives the foods of the carbs that a change of the mode deleted to the ones that are read again
    ///     (<see cref="ITreatmentPublisher.ReturnFoodsAsync"/>), before any other food is attributed to these.
    /// </summary>
    /// <returns>Whether the foods were given, or there can be none. A failure is recorded as a failed publish.</returns>
    private async Task<bool> ReturnFoodsAsync(
        GlookoConnectorConfiguration config, SyncResult result, HashSet<SyncDataType> activeTypes, CancellationToken cancellationToken)
    {
        if (!activeTypes.Contains(SyncDataType.CarbIntake)
            || config.ReadState is not ({ Importing: true } or { DeleteStopped: true })
            || await ReturnFoodsAsync(complete: false, cancellationToken))
            return true;

        RecordPublishOutcome(result, SyncDataType.CarbIntake, 0, success: false);
        return false;
    }

    private async Task<bool> ReturnFoodsAsync(bool complete, CancellationToken cancellationToken)
    {
        if (Publisher is not { IsAvailable: true } publisher)
            return true;

        try
        {
            await publisher.Treatments.ReturnFoodsAsync(ConnectorSource, complete, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogError(ex, "[{ConnectorSource}] Could not give the foods of deleted carbs to the ones read again", ConnectorSource);
            return false;
        }
    }

    /// <summary>
    ///     Attributes the entries that wait for a match to the carb intakes the store holds under their legacy ids,
    ///     through the meal matching service. A failure is only logged: the entries are already in the catalog.
    /// </summary>
    /// <param name="standIns">The legacy id that can hold the carbs of a meal in its place, by that of the meal.</param>
    private async Task AttributeFoodEntriesAsync(
        List<GlookoFoodEntryImport> foodEntryImports,
        IReadOnlyList<ConnectorFoodEntry> importedEntries,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? standIns = null)
    {
        if (importedEntries.Count == 0
            || _mealMatchLinker == null
            || Publisher is not { IsAvailable: true } publisher)
            return;

        var pendingEntries = importedEntries
            .Where(e => e.Status == ConnectorFoodEntryStatus.Pending)
            .ToList();

        if (pendingEntries.Count == 0) return;

        var carbLegacyIdByExternalEntryId = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var import in foodEntryImports)
            carbLegacyIdByExternalEntryId.TryAdd(import.Entry.ExternalEntryId.Trim(), import.CarbIntakeLegacyId);

        var carbLegacyIdByEntry = pendingEntries
            .Select(e => (Entry: e, LegacyId: carbLegacyIdByExternalEntryId.GetValueOrDefault(e.ExternalEntryId)))
            .Where(e => e.LegacyId != null)
            .ToList();

        if (carbLegacyIdByEntry.Count == 0) return;

        IReadOnlyDictionary<string, CarbIntake> storedCarbs;
        try
        {
            storedCarbs = await publisher.Treatments.GetStoredCarbIntakesAsync(
                [
                    .. carbLegacyIdByEntry.SelectMany(e => new[] { e.LegacyId, standIns?.GetValueOrDefault(e.LegacyId!) })
                        .OfType<string>().Distinct(StringComparer.Ordinal),
                ],
                cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Failed to read the stored carb intakes, so {Count} food entries are not attributed",
                ConnectorSource, carbLegacyIdByEntry.Count);
            return;
        }

        var attributedCount = 0;

        foreach (var (entry, legacyId) in carbLegacyIdByEntry)
        {
            if (!storedCarbs.TryGetValue(legacyId!, out var carbIntake)
                && !(standIns?.GetValueOrDefault(legacyId!) is { } standIn && storedCarbs.TryGetValue(standIn, out carbIntake)))
                continue;

            try
            {
                if (await _mealMatchLinker.LinkAsync(
                        entry.Id, carbIntake.Id, entry.Carbs, timeOffsetMinutes: 0, cancellationToken)
                    == AcceptMatchOutcome.Linked)
                    attributedCount++;
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                _logger.LogWarning(ex,
                    "[{ConnectorSource}] Failed to attribute food entry {FoodEntryId} to CarbIntake {CarbIntakeId}",
                    ConnectorSource, entry.Id, carbIntake.Id);
            }
        }

        _logger.LogInformation("[{ConnectorSource}] Attributed {Count}/{Total} food entries to carb intakes",
            ConnectorSource, attributedCount, pendingEntries.Count);
    }

    /// <summary>
    ///     Fetches comprehensive batch data from all v2 Glooko endpoints.
    /// </summary>
    /// <remarks>
    ///     One endpoint being down costs only the types it carries, so each is recorded through
    ///     <see cref="BaseConnectorService{TConfig}.RecordFetchFailure"/> and the rest of the batch
    ///     still fetches and publishes.
    /// </remarks>
    private async Task<GlookoBatchData?> FetchBatchDataAsync(
        GlookoSyncContext context,
        DateTime fromDate,
        DateTime toDate,
        HashSet<SyncDataType> activeTypes,
        SyncResult result)
    {
        var patientCode = EnsureAuthenticatedAndGetCode(context);
        if (patientCode == null) return null;

        context.FeedsReadInFull.Clear();
        context.FailedFeeds.Clear();
        _logger.LogInformation("Fetching comprehensive Glooko data from {From:yyyy-MM-dd} to {To:yyyy-MM-dd}", fromDate, toDate);

        var batchData = new GlookoBatchData();

        // An endpoint's types are what its payload feeds downstream in FetchAndMapViaV2Async, not
        // what the endpoint is named: foods become carb intakes as well as catalog entries, a bolus
        // carries its own wizard carbs, and all three basal endpoints map to temp basals (suspends
        // additionally to a pump-mode span).
        var paused = true;
        batchData.Foods = WithKnownDeletions(context, GlookoConstants.FoodsPath, await ReadAsync<GlookoFood>(
            GlookoConstants.FoodsPath, "foods", SyncDataType.CarbIntake, SyncDataType.Food));
        batchData.ScheduledBasals = WithKnownDeletions(context, GlookoConstants.ScheduledBasalsPath, await ReadAsync<GlookoBasal>(
            GlookoConstants.ScheduledBasalsPath, "scheduledBasals", SyncDataType.TempBasals));
        batchData.NormalBoluses = WithKnownDeletions(context, GlookoConstants.NormalBolusesPath, await ReadAsync<GlookoBolus>(
            GlookoConstants.NormalBolusesPath, "normalBoluses", SyncDataType.Boluses, SyncDataType.CarbIntake));
        batchData.Readings = WithKnownDeletions(context, GlookoConstants.CgmReadingsPath, await ReadAsync<GlookoCgmReading>(
            GlookoConstants.CgmReadingsPath, "readings", SyncDataType.Glucose));
        batchData.MeterReadings = WithKnownDeletions(context, GlookoConstants.MeterReadingsPath, await ReadAsync<GlookoMeterReading>(
            GlookoConstants.MeterReadingsPath, "readings", SyncDataType.ManualBG));
        batchData.SuspendBasals = WithKnownDeletions(context, GlookoConstants.SuspendBasalsPath, await ReadAsync<GlookoSuspendBasal>(
            GlookoConstants.SuspendBasalsPath, "suspendBasals", SyncDataType.StateSpans, SyncDataType.TempBasals));
        batchData.TempBasals = WithKnownDeletions(context, GlookoConstants.TemporaryBasalsPath, await ReadAsync<GlookoTempBasal>(
            GlookoConstants.TemporaryBasalsPath, "temporaryBasals", SyncDataType.TempBasals));

        _logger.LogInformation(
            "[{ConnectorSource}] Fetched Glooko batch data summary: "
            + "Readings={ReadingsCount}, MeterReadings={MeterReadingsCount}, Foods={FoodsCount}, "
            + "NormalBoluses={BolusCount}, TempBasals={TempBasalCount}, "
            + "ScheduledBasals={ScheduledBasalCount}, Suspends={SuspendCount}",
            ConnectorSource,
            batchData.Readings?.Length ?? 0,
            batchData.MeterReadings?.Length ?? 0,
            batchData.Foods?.Length ?? 0,
            batchData.NormalBoluses?.Length ?? 0,
            batchData.TempBasals?.Length ?? 0,
            batchData.ScheduledBasals?.Length ?? 0,
            batchData.SuspendBasals?.Length ?? 0);

        return batchData;

        async Task<T[]?> ReadAsync<T>(string endpoint, string property, params SyncDataType[] types)
        {
            if (!paused)
                await Task.Delay(_endpointPause, Clock, context.CancellationToken);
            paused = false;

            try
            {
                var feed = await ReadV2FeedAsync<T>(context, endpoint, property, fromDate, toDate);
                if (!feed.HoldsItsList)
                    throw WithoutTheList(endpoint);
                if (feed.InFull)
                    context.FeedsReadInFull.Add(endpoint);
                if (feed.CutOff is { } reason)
                    RecordCutOff(result, activeTypes, types, reason);
                return feed.Records;
            }
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
            {
                // A payload that arrived but would not parse loses the same data as one that never
                // arrived, so both land here.
                _logger.LogWarning(ex,
                    "Failed to fetch or parse {Endpoint}. Continuing with other endpoints.", endpoint);

                context.FailedFeeds.Add(endpoint);
                foreach (var type in types)
                    RecordFetchFailure(result, type, activeTypes, failure: FetchFailure.Of(ex));
                return null;
            }
        }
    }

    /// <summary>What a V2 feed holds for a window.</summary>
    /// <param name="Records">The records read, or null when Glooko sent a last page without a list.</param>
    /// <param name="InFull">Whether these are known to be all the feed has in the window.</param>
    /// <param name="CutOff">Why records are missing that the feed is known or likely to have, or null.</param>
    /// <param name="HoldsItsList">False for an answer that is no last page and does not hold the list.</param>
    private sealed record V2Feed<T>(T[]? Records, bool InFull, FetchFailure? CutOff = null, bool HoldsItsList = true);

    /// <summary>
    ///     Reads a V2 feed over a window, on from the cursor of each answer that does not hold the rest. An answer holds
    ///     the rest when Glooko says so, or when it says nothing of pages and has fewer records than the limit. A failure
    ///     of the first request throws; a later one costs the pages after it, as an answer without a usable cursor does.
    /// </summary>
    /// <remarks>
    ///     No captured V2 answer shows a second page. The feeds are those SSV2 pages, so an answer is taken to carry the
    ///     same envelope. One that repeats the cursor it was asked from is the page before it again, from a route that
    ///     does not read the cursor, so its records are left out: stored twice, they would double a dose without a guid.
    /// </remarks>
    private async Task<V2Feed<T>> ReadV2FeedAsync<T>(
        GlookoSyncContext context, string endpoint, string property, DateTime fromDate, DateTime toDate)
    {
        List<T>? records = null;
        var limit = V2RecordLimit(fromDate, toDate);
        var cursor = new GlookoSsv2Cursor(IsoTimestamp.Format(fromDate), GlookoConstants.LegacyLastGuid);

        for (var page = 0; page < GlookoConstants.Ssv2MaxPages; page++)
        {
            T[]? batch;
            JsonElement answer;
            try
            {
                if (page > 0)
                    await Task.Delay(_endpointPause, Clock, context.CancellationToken);

                answer = (await FetchFromGlookoEndpointWithRetry(
                    context, ConstructV2Url(context, endpoint, fromDate, toDate, cursor)))!.Value;
                batch = answer.TryGetProperty(property, out var sent) ? sent.Deserialize<T[]>() : null;
            }
            catch (Exception ex) when (page > 0 && ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Page {Page} of {Endpoint} failed", ConnectorSource, page + 1, endpoint);
                return new V2Feed<T>([.. records!], InFull: false, FetchFailure.Of(ex));
            }

            var paged = answer.TryGetProperty("lastPage", out var lastPage);
            if (batch is null && paged && lastPage.ValueKind == JsonValueKind.True)
                return new V2Feed<T>(records?.ToArray(), InFull: false);
            if (batch is null && page == 0)
                return new V2Feed<T>(null, InFull: false, HoldsItsList: false);
            if (batch is null)
                break;

            var last = paged
                ? lastPage.ValueKind == JsonValueKind.True
                : batch.Length < limit;
            var (updatedAt, guid) = (TextOf("lastUpdatedAt"), TextOf("lastGuid"));
            var next = new GlookoSsv2Cursor(updatedAt ?? cursor.LastUpdatedAt, guid ?? cursor.LastGuid);
            if (!last && page > 0 && (updatedAt ?? guid) is not null && next == cursor)
                break;

            (records ??= []).AddRange(batch);
            if (last || batch.Length == 0)
                return new V2Feed<T>([.. records], InFull: last);
            if (next == cursor)
                break;

            cursor = next;

            string? TextOf(string name) =>
                answer.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        _logger.LogWarning(
            "[{ConnectorSource}] Glooko cut off its answer for {Endpoint} and gave no cursor to read on from",
            ConnectorSource, endpoint);
        return new V2Feed<T>([.. records!], InFull: false, ConnectorSyncReason.FetchFailed);
    }

    /// <summary>
    ///     The failure of an answer that does not hold the list it was asked for. A last page may leave the list out for
    ///     having no records, so it is not one, but it does not count as read in full either.
    /// </summary>
    private static InvalidDataException WithoutTheList(string endpoint) =>
        new($"Glooko's answer for {endpoint} does not hold its records");

    private void RecordCutOff(
        SyncResult result, HashSet<SyncDataType> activeTypes, IEnumerable<SyncDataType> types, FetchFailure failure)
    {
        foreach (var type in types)
            RecordFetchFailure(result, type, activeTypes, $"Glooko sent only a part of {type}", failure);
    }

    private static readonly string[] BasalFeeds =
        [GlookoConstants.ScheduledBasalsPath, GlookoConstants.TemporaryBasalsPath, GlookoConstants.SuspendBasalsPath];

    /// <summary>
    ///     <paramref name="records"/>, each guid as it was sent last, without the deletions that are not certain: when the
    ///     feed was not read in full, a live record with the same stored row may be among those not read
    ///     (<see cref="IGlookoDeletable.IsNamedByGuid"/>).
    /// </summary>
    private static T[]? WithKnownDeletions<T>(GlookoSyncContext context, string feed, T[]? records)
        where T : class, IGlookoDeletable
    {
        if (records is null)
            return null;

        var last = records.Where(record => !string.IsNullOrEmpty(record?.Guid))
            .GroupBy(record => record.Guid!, StringComparer.Ordinal).ToDictionary(same => same.Key, same => same.Last());
        var inFull = context.FeedsReadInFull.Contains(feed);
        return
        [
            .. records.Where(record => record is null
                || ((string.IsNullOrEmpty(record.Guid) || ReferenceEquals(last[record.Guid], record))
                    && (inFull || record.IsNamedByGuid || !record.IsDeleted))),
        ];
    }

    /// <summary>
    ///     Reads an SSV2 feed with its deleted records. A cursor read holds only what changed, so from the first record it
    ///     does not settle (<paramref name="unsettledFrom"/>) the live records are read again by time. The deleted ones
    ///     of an earlier run are left out, since it settled them. When the second read does not reach the end, the deletions
    ///     are left out and the cursor stays, so the next run reads them again. One that answers with no record at all
    ///     would do so each time, so it lets the cursor move on.
    /// </summary>
    private async Task<T[]> FetchSsv2WithDeletionsAsync<TPage, T>(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes, SyncDataType[] dataTypes,
        string feed, Func<TPage, T[]?> selectRecords, Func<IEnumerable<T?>, DateTime?> unsettledFrom, bool incremental,
        DateTime? startDate)
        where TPage : GlookoSsv2Page
        where T : class, IGlookoDeletable
    {
        var records = await FetchSsv2BatchResourceAsync(
            context, result, activeTypes, dataTypes, feed, selectRecords, incremental, startDate);
        if (context.FeedsReadFromCursor.Contains(feed) && unsettledFrom(records) is { } from)
        {
            context.FeedsReadInFull.Remove(feed);
            var startAgain = from.Date > DateTime.MinValue ? from.Date.AddDays(-1) : from.Date;
            var second = await FetchSsv2BatchResourceAsync(
                context, result, activeTypes, dataTypes, feed, selectRecords, incremental: false, startAgain);
            if (second.Length > 0 && !context.FeedsReadInFull.Contains(feed))
            {
                context.PendingSsv2Cursors.Remove(feed);
                if (context.CutOffFeeds.Add(feed))
                    RecordCutOff(result, activeTypes, dataTypes, ConnectorSyncReason.FetchFailed);
            }

            var live = second.Where(record => record is { IsDeleted: false }).ToArray();
            var again = live.Select(KeyOf).ToHashSet();
            records = [.. live, .. records.Where(record => record is not null && !again.Contains(KeyOf(record)))];
        }

        return WithKnownDeletions(context, feed, records)!;

        static string KeyOf(T record) => string.IsNullOrEmpty(record.Guid) ? JsonSerializer.Serialize(record) : record.Guid;
    }

    private static List<string> ShortBasalFeeds(GlookoSyncContext context) =>
        [.. BasalFeeds.Where(path => !context.FeedsReadInFull.Contains(path))];

    /// <summary>
    ///     Fetches only the V2 foods endpoint. Used by the V3 sync path to get
    ///     rich food metadata (externalId, brand) that V3 histories doesn't provide.
    /// </summary>
    private async Task<GlookoFood[]?> FetchV2FoodsAsync(
        GlookoSyncContext context, DateTime fromDate, DateTime toDate, HashSet<SyncDataType> activeTypes,
        SyncResult result)
    {
        try
        {
            var foods = await ReadV2FeedAsync<GlookoFood>(context, GlookoConstants.FoodsPath, "foods", fromDate, toDate);
            if (foods.CutOff is { } reason)
                RecordCutOff(result, activeTypes, [SyncDataType.Food], reason);

            _logger.LogInformation("[{ConnectorSource}] Fetched {Count} V2 food records for metadata enrichment",
                ConnectorSource, foods.Records?.Length ?? 0);
            context.ClockCheck.Add("food timestamp", foods.Records, food => food.Timestamp);
            return foods.Records;
        }
        catch (Exception ex) when (ex is GlookoDataForbiddenException || ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
        {
            _logger.LogWarning(ex, "[{ConnectorSource}] Failed to fetch V2 foods for metadata enrichment", ConnectorSource);
            NoteRequestFailure(FetchFailure.Of(ex));
            RecordFetchFailure(result, SyncDataType.Food, activeTypes);
            return null;
        }
    }

    /// <summary>
    ///     Fetches every record of an SSV2 resource via cursor pagination, returning the raw records for the
    ///     caller to map. In incremental mode the scan resumes from the stored per-resource cursor so only
    ///     server-side updates since the last sync are pulled; in explicit-range mode (the
    ///     reset/backfill path, signalled by a non-null sync window) the stored cursor is bypassed and the
    ///     scan runs from the beginning, leaving the incremental cursor untouched.
    /// </summary>
    /// <remarks>
    ///     The cursor the scan reached is left in <see cref="GlookoSyncContext.PendingSsv2Cursors"/>, not
    ///     stored: the caller stores it with <see cref="CommitSsv2CursorsAsync"/> once the records fetched
    ///     under it have been published, so a failed or cancelled publish refetches them next sync.
    /// </remarks>
    /// <param name="resource">SSV2 resource path (e.g. <c>/api/v2/cgm/egvs</c>).</param>
    /// <param name="selectRecords">Projects a deserialized page to its record array.</param>
    /// <param name="incremental">When true, resume from <paramref name="stored"/>.</param>
    /// <param name="startDate">Optional clinical-time floor (fake-UTC); null reads from the cursor alone.</param>
    /// <param name="stored">The cursor stored for <paramref name="resource"/>; null in explicit-range mode or when none is stored.</param>
    /// <param name="cursorKeys">Where the cursor the scan reaches is stored.</param>
    private async Task<List<TRecord>> FetchSsv2Async<TPage, TRecord>(
        GlookoSyncContext context,
        string resource,
        Func<TPage, TRecord[]?> selectRecords,
        bool incremental,
        DateTime? startDate,
        GlookoSsv2Cursor? stored,
        IReadOnlyList<string> cursorKeys)
        where TPage : GlookoSsv2Page
    {
        var initialUpdatedAt = stored?.LastUpdatedAt ?? GlookoConstants.Ssv2InitialLastUpdatedAt;
        var initialGuid = stored?.LastGuid ?? GlookoConstants.Ssv2InitialLastGuid;
        var lastUpdatedAt = initialUpdatedAt;
        var lastGuid = initialGuid;

        var all = new List<TRecord>();
        context.CutOffFeeds.Remove(resource);

        for (var page = 0; page < GlookoConstants.Ssv2MaxPages; page++)
        {
            var url = ConstructSsv2Url(
                resource, startDate, lastUpdatedAt, lastGuid,
                withDeleted: typeof(TRecord).IsAssignableTo(typeof(IGlookoDeletable)));
            var result = await FetchFromGlookoEndpointWithRetry(context, url);
            if (!result.HasValue) break;

            var pageData = JsonSerializer.Deserialize<TPage>(result.Value.GetRawText());
            var batch = pageData == null ? null : selectRecords(pageData);
            if (batch is null && pageData?.LastPage != true)
            {
                if (page == 0)
                    throw WithoutTheList(resource);

                _logger.LogWarning("[{ConnectorSource}] Page {Page} of {Resource} does not hold its records",
                    ConnectorSource, page + 1, resource);
                context.CutOffFeeds.Add(resource);
            }

            if (batch is { Length: > 0 })
                all.AddRange(batch);

            if (pageData is { LastPage: true } && batch is not null)
                context.FeedsReadInFull.Add(resource);

            // Stop on a null/empty page.
            if (pageData == null || batch is not { Length: > 0 })
                break;

            // Advance to this page's resume watermark *before* the last-page check, so the final page's
            // cursor is captured too. Otherwise the next incremental sync re-fetches that page.
            var prevUpdatedAt = lastUpdatedAt;
            var prevGuid = lastGuid;
            lastUpdatedAt = pageData.LastUpdatedAt ?? lastUpdatedAt;
            lastGuid = pageData.LastGuid ?? lastGuid;

            if (pageData.LastPage == true)
                break;

            // Loop guard: a non-last page that fails to move the cursor would otherwise spin forever.
            if (lastUpdatedAt == prevUpdatedAt && lastGuid == prevGuid)
            {
                _logger.LogWarning("[{ConnectorSource}] SSV2 {Resource} cursor did not advance; stopping pagination",
                    ConnectorSource, resource);
                if (!(pageData.LastPage ?? batch.Length < GlookoConstants.Ssv2PageSize))
                    context.CutOffFeeds.Add(resource);
                break;
            }

            // The next incremental run reads on from the cursor this one stores; a range read stores none.
            if (page == GlookoConstants.Ssv2MaxPages - 1 && !incremental)
                context.CutOffFeeds.Add(resource);
        }

        // Held for incremental scans only, and only when the cursor actually advanced from where this
        // run started (so a no-op pass never rewrites the stored watermark or the epoch default).
        if (incremental && (lastUpdatedAt != initialUpdatedAt || lastGuid != initialGuid))
            context.PendingSsv2Cursors[resource] = (new GlookoSsv2Cursor(lastUpdatedAt, lastGuid), cursorKeys);

        _logger.LogInformation("[{ConnectorSource}] SSV2 {Resource} fetched {Count} records (incremental={Incremental})",
            ConnectorSource, resource, all.Count, incremental);
        return all;
    }

    /// <summary>
    ///     Stores the cursors <see cref="FetchSsv2Async{TPage,TRecord}"/> reached for
    ///     <paramref name="resources"/>, once the publish their records fed has landed. A resource whose
    ///     publish did not land keeps its stored cursor, so the next sync fetches its records again.
    ///     An incremental run is then done with the resources that answered
    ///     (<see cref="GlookoSyncContext.SettledFeeds"/>); a ranged one stores no cursor and starts over whole.
    /// </summary>
    private async Task CommitSsv2CursorsAsync(
        GlookoSyncContext context, SyncResult result, bool landed, params string[] resources)
    {
        if (!landed)
        {
            context.SettledFeeds.Pass(result);
            return;
        }

        foreach (var resource in resources)
        {
            if (!context.PendingSsv2Cursors.Remove(resource, out var reached))
                continue;
            foreach (var key in reached.Keys)
                await SetVendorStateAsync(key, reached.Cursor, context.CancellationToken);
        }

        if (context.ReadsFromCursors)
            context.SettledFeeds.Settle(result, resources.Where(resource => !context.FailedFeeds.Contains(resource)));
    }

    /// <summary>
    ///     Whether a publish left nothing behind to retry: it was accepted, or the type was off or the
    ///     batch empty, so there was nothing to publish.
    /// </summary>
    private static bool Landed<T>(
        HashSet<SyncDataType> activeTypes, SyncDataType dataType, ICollection<T> records, bool published) =>
        published || !activeTypes.Contains(dataType) || records.Count == 0;

    /// <summary>
    ///     SSV2 sync pass: glucose from the granular egvs feed, and boluses / carbs / manual BG / state
    ///     spans / temp basals via the same v2 batch mappers but fetched incrementally by cursor. In
    ///     incremental mode each resource omits <c>startDate</c> and relies solely on its stored cursor;
    ///     a backfill passes the clinical floor, if it has one, and bypasses the cursor.
    ///     Each resource is fetched in isolation: if one feed fails (network, server error, malformed
    ///     page) its data types are reported as failed fetches in <paramref name="result"/> and the rest
    ///     of the pass still imports.
    /// </summary>
    private async Task FetchAndMapViaSsv2Async(
        GlookoSyncContext context,
        DateTime? from,
        DateTime to,
        bool incremental,
        HashSet<SyncDataType> activeTypes,
        SyncResult result,
        CancellationToken cancellationToken)
    {
        var config = context.Config;
        context.ReadsFromCursors = incremental;
        if (!incremental)
            context.CutOffFeeds.Clear();
        context.PendingSsv2Cursors.Clear();
        context.FeedsReadFromCursor.Clear();
        context.FeedsCatchingUp.Clear();
        context.FeedsReadInFull.Clear();
        context.FailedFeeds.Clear();

        // Incremental syncs resume purely from each resource's stored cursor; an explicit-range backfill
        // passes the clinical floor when it has one. egvs ignores startDate server-side, since its cursor
        // is authoritative, but it gets the same floor as the other resources rather than a special case.
        DateTime? batchStart = incremental ? null : from;

        if (activeTypes.Contains(SyncDataType.Glucose))
        {
            var egvs = await FetchSsv2WithDeletionsAsync<GlookoEgvPage, GlookoEgv>(
                context,
                result,
                activeTypes,
                [SyncDataType.Glucose],
                GlookoConstants.Ssv2EgvsPath,
                p => p.Egvs,
                unsettledFrom: _ => null,
                incremental,
                batchStart);
            context.RepeatedHourCheck.Add(
                "CGM readings", egvs.Where(egv => egv is { Calculated: false, SoftDeleted: false }),
                egv => GlookoTimeMapper.ParseUtc(egv.DisplayTime), egv => egv.SyncTimestamp, egv => egv.SystemTime);
            var egvGlucose = context.SensorGlucoseMapper.TransformEgvsToSensorGlucose(egvs).ToList();
            await CommitSsv2CursorsAsync(context, result,
                Landed(activeTypes, SyncDataType.Glucose, egvGlucose,
                    await PublishSensorGlucoseAsync(context, egvGlucose, result, activeTypes, cancellationToken))
                && await RemoveDeletedGlucoseAsync(activeTypes, context.SensorGlucoseMapper.DeletedIds(egvs), cancellationToken),
                GlookoConstants.Ssv2EgvsPath);
        }

        var (treatments, basals) = (context.V4TreatmentMapper, context.TempBasalMapper);
        var batchData = new GlookoBatchData
        {
            NormalBoluses = await FetchSsv2WithDeletionsAsync<GlookoNormalBolusPage, GlookoBolus>(
                context,
                result,
                activeTypes,
                [SyncDataType.Boluses, SyncDataType.CarbIntake],
                GlookoConstants.NormalBolusesPath, p => p.NormalBoluses, treatments.UnsettledFrom, incremental, batchStart),
            ScheduledBasals = await FetchSsv2WithDeletionsAsync<GlookoScheduledBasalPage, GlookoBasal>(
                context,
                result,
                activeTypes,
                [SyncDataType.TempBasals],
                GlookoConstants.ScheduledBasalsPath, p => p.ScheduledBasals, basals.UnsettledFrom, incremental, batchStart),
            TempBasals = await FetchSsv2WithDeletionsAsync<GlookoTemporaryBasalPage, GlookoTempBasal>(
                context,
                result,
                activeTypes,
                [SyncDataType.TempBasals],
                GlookoConstants.TemporaryBasalsPath, p => p.TemporaryBasals, basals.UnsettledFrom, incremental, batchStart),
            SuspendBasals = await FetchSsv2WithDeletionsAsync<GlookoSuspendBasalPage, GlookoSuspendBasal>(
                context,
                result,
                activeTypes,
                [SyncDataType.StateSpans, SyncDataType.TempBasals],
                GlookoConstants.SuspendBasalsPath, p => p.SuspendBasals, basals.UnsettledFrom, incremental, batchStart),
            MeterReadings = await FetchSsv2WithDeletionsAsync<GlookoMeterReadingPage, GlookoMeterReading>(
                context,
                result,
                activeTypes,
                [SyncDataType.ManualBG],
                GlookoConstants.MeterReadingsPath, p => p.Readings, context.SensorGlucoseMapper.UnsettledFrom, incremental, batchStart),
            Foods = await FetchSsv2WithDeletionsAsync<GlookoFoodPage, GlookoFood>(
                context,
                result,
                activeTypes,
                [SyncDataType.CarbIntake, SyncDataType.Food],
                GlookoConstants.FoodsPath, p => p.Foods, treatments.UnsettledFrom, incremental, batchStart),
        };
        var basalRead = new GlookoBasalRead(
            incremental ? null : (from ?? DateTime.MinValue, to), ShortBasalFeeds(context), []);

        await CommitSsv2CursorsAsync(context, result,
            await MapAndPublishV2BatchAsync(context, batchData, basalRead, activeTypes, result, cancellationToken),
            GlookoConstants.NormalBolusesPath, GlookoConstants.ScheduledBasalsPath,
            GlookoConstants.TemporaryBasalsPath, GlookoConstants.SuspendBasalsPath,
            GlookoConstants.MeterReadingsPath, GlookoConstants.FoodsPath);

        // Pen injections — manual insulin logged via pen: injection_boluses → Bolus, injection_basals →
        // BasalInjection. The v3 path covers these via its gkInsulin* series; the windowed v2 batch path
        // does not. Critical for MDI users, who have no pump bolus/basal data at all.
        if (activeTypes.Contains(SyncDataType.Boluses) || activeTypes.Contains(SyncDataType.BasalInjections))
        {
            var injectionBoluses = await FetchSsv2WithDeletionsAsync<GlookoInjectionBolusPage, GlookoInjectionInsulin>(
                context,
                result,
                activeTypes,
                [SyncDataType.Boluses],
                GlookoConstants.Ssv2InjectionBolusesPath,
                p => p.InjectionBoluses,
                treatments.UnsettledFrom,
                incremental,
                batchStart);
            var injectionBasals = await FetchSsv2WithDeletionsAsync<GlookoInjectionBasalPage, GlookoInjectionInsulin>(
                context,
                result,
                activeTypes,
                [SyncDataType.BasalInjections],
                GlookoConstants.Ssv2InjectionBasalsPath,
                p => p.InjectionBasals,
                treatments.UnsettledFrom,
                incremental,
                batchStart);

            var (penBasals, penBoluses) = context.V4TreatmentMapper.MapSsv2InjectionInsulin(injectionBasals, injectionBoluses);
            TakeDoses(activeTypes, SyncDataType.BasalInjections,
                context.V4TreatmentMapper.DoseRecords(GlookoV4TreatmentMapper.InjectionBasalKind, injectionBasals), "pen basals");
            TakeDoses(activeTypes, SyncDataType.Boluses,
                context.V4TreatmentMapper.DoseRecords(GlookoV4TreatmentMapper.InjectionBolusKind, injectionBoluses), "pen boluses");

            var (leftOutPenBasals, leftOutPenBoluses) = MovesRows
                ? treatments.LeftOutRows(injectionBasals, injectionBoluses) : ([], []);
            await MoveStoredInsulinAsync(
                context, result, activeTypes, UnreadFeeds(context, PenInsulinFeeds), [],
                [.. penBoluses, .. RowsOf(leftOutPenBoluses)], [.. penBasals, .. RowsOf(leftOutPenBasals)], cancellationToken);
            var penLanded = await MoveLeftOutDosesAsync(
                context, result, activeTypes, leftOutPenBasals, leftOutPenBoluses, cancellationToken);

            penLanded &= Landed(activeTypes, SyncDataType.Boluses, penBoluses,
                await PublishInsulinAsync(context,
                    () => PublishFeedsAsync(context, result, activeTypes, penBoluses, bolus => bolus.Timestamp, cancellationToken,
                        GlookoConstants.Ssv2InjectionBolusesPath)));
            penLanded &= Landed(activeTypes, SyncDataType.BasalInjections, penBasals,
                await PublishInsulinAsync(context,
                    () => PublishFeedsAsync(context, result, activeTypes, penBasals, dose => dose.Timestamp, cancellationToken,
                        GlookoConstants.Ssv2InjectionBasalsPath)));
            penLanded = penLanded && await RemoveDeletedDosesAsync(
                context, activeTypes, treatments.DeletedRows(injectionBasals, injectionBoluses, penBasals, penBoluses),
                cancellationToken);
            await CommitSsv2CursorsAsync(context, result, penLanded,
                GlookoConstants.Ssv2InjectionBolusesPath, GlookoConstants.Ssv2InjectionBasalsPath);
        }

        // App-logged insulin doses — cgm/insulin_events: doses logged in the app by CGM-only/MDI users,
        // not pump-delivered. "fast_acting" → rapid Bolus, "long_acting"/"intermediate" → BasalInjection.
        // Distinct from the pen-injection feeds above (which carry a product name); this feed has none, so
        // DIA/peak is resolved by category.
        if (activeTypes.Contains(SyncDataType.Boluses) || activeTypes.Contains(SyncDataType.BasalInjections))
        {
            var insulinEvents = await FetchSsv2WithDeletionsAsync<GlookoInsulinEventPage, GlookoSsv2InsulinEvent>(
                context,
                result,
                activeTypes,
                [SyncDataType.Boluses, SyncDataType.BasalInjections],
                GlookoConstants.Ssv2InsulinEventsPath,
                p => p.InsulinEvents,
                treatments.UnsettledFrom,
                incremental,
                batchStart);

            var (eventBasals, eventBoluses) = context.V4TreatmentMapper.MapSsv2InsulinEvents(insulinEvents);
            var logged = context.V4TreatmentMapper.DoseRecords(insulinEvents);
            TakeDoses(activeTypes, SyncDataType.BasalInjections, logged.Basals, "logged basals");
            TakeDoses(activeTypes, SyncDataType.Boluses, logged.Boluses, "logged boluses");

            var (leftOutEventBasals, leftOutEventBoluses) = MovesRows
                ? treatments.LeftOutRows(insulinEvents) : ([], []);
            await MoveStoredInsulinAsync(
                context, result, activeTypes, UnreadFeeds(context, LoggedInsulinFeeds), [],
                [.. eventBoluses, .. RowsOf(leftOutEventBoluses)], [.. eventBasals, .. RowsOf(leftOutEventBasals)], cancellationToken);
            var eventLanded = await MoveLeftOutDosesAsync(
                context, result, activeTypes, leftOutEventBasals, leftOutEventBoluses, cancellationToken);

            eventLanded &= Landed(activeTypes, SyncDataType.Boluses, eventBoluses,
                await PublishInsulinAsync(context,
                    () => PublishFeedsAsync(context, result, activeTypes, eventBoluses, bolus => bolus.Timestamp, cancellationToken,
                        GlookoConstants.Ssv2InsulinEventsPath)));
            eventLanded &= Landed(activeTypes, SyncDataType.BasalInjections, eventBasals,
                await PublishInsulinAsync(context,
                    () => PublishFeedsAsync(context, result, activeTypes, eventBasals, dose => dose.Timestamp, cancellationToken,
                        GlookoConstants.Ssv2InsulinEventsPath)));
            eventLanded = eventLanded && await RemoveDeletedDosesAsync(
                context, activeTypes, treatments.DeletedRows(insulinEvents, eventBasals, eventBoluses), cancellationToken);
            await CommitSsv2CursorsAsync(context, result, eventLanded, GlookoConstants.Ssv2InsulinEventsPath);
        }

        // Extended/dual-wave boluses — square (all-extended) or dual (immediate + extended) deliveries
        // with a duration, and the carbs entered with them. Net-new vs the windowed path and the v3 graph
        // (no extended-bolus series).
        if (activeTypes.Contains(SyncDataType.Boluses) || activeTypes.Contains(SyncDataType.CarbIntake))
        {
            const string feed = GlookoConstants.Ssv2ExtendedBolusesPath;
            var extended = await FetchSsv2WithDeletionsAsync<GlookoExtendedBolusPage, GlookoExtendedBolus>(
                context,
                result,
                activeTypes,
                [SyncDataType.Boluses, SyncDataType.CarbIntake],
                feed,
                p => p.ExtendedBoluses,
                treatments.UnsettledFrom,
                incremental,
                batchStart);
            var (extendedBoluses, extendedCarbs) = context.V4TreatmentMapper.MapSsv2ExtendedBoluses(extended);
            TakeDoses(activeTypes, SyncDataType.Boluses, context.V4TreatmentMapper.DoseRecords(extended), "extended boluses");

            // The other insulin of the run is stored by now, so this feed holds none of it back when Glooko does not send it.
            var leftOutExtended = MovesRows ? treatments.LeftOutRows(extended) : [];
            await MoveStoredInsulinAsync(
                context, result, activeTypes, [], [], [.. extendedBoluses, .. RowsOf(leftOutExtended)], [], cancellationToken);
            var extendedLanded = await MoveLeftOutDosesAsync(
                context, result, activeTypes, [], leftOutExtended, cancellationToken);

            extendedLanded &= Landed(activeTypes, SyncDataType.Boluses, extendedBoluses,
                await PublishInsulinAsync(context, () => PublishFeedsAsync(
                    context, result, activeTypes, extendedBoluses, bolus => bolus.Timestamp, cancellationToken, feed)));
            extendedLanded &= Landed(activeTypes, SyncDataType.CarbIntake, extendedCarbs,
                await PublishFeedsAsync(
                    context, result, activeTypes, extendedCarbs, intake => intake.Timestamp, cancellationToken, feed));
            extendedLanded = extendedLanded && await RemoveDeletedDosesAsync(
                context, activeTypes, treatments.DeletedRows(extended, extendedBoluses, extendedCarbs), cancellationToken);
            await CommitSsv2CursorsAsync(context, result, extendedLanded, feed);
        }

        // Standalone carbs — app-logged carb entries not tied to a bolus (v3 carbAll equivalent),
        // additional to the carbs derived from bolus.carbsInput + foods in MapAndPublishV2BatchAsync
        // (PublishRecordTypeAsync accumulates the count).
        if (activeTypes.Contains(SyncDataType.CarbIntake))
        {
            var carbsEvents = await FetchSsv2WithDeletionsAsync<GlookoCarbsEventPage, GlookoSsv2CarbsEvent>(
                context,
                result,
                activeTypes,
                [SyncDataType.CarbIntake],
                GlookoConstants.Ssv2CarbsEventsPath,
                p => p.CarbsEvents,
                treatments.UnsettledFrom,
                incremental,
                batchStart);
            var standaloneCarbs = treatments.MapSsv2CarbsEvents(carbsEvents);
            var carbsLanded = Landed(activeTypes, SyncDataType.CarbIntake, standaloneCarbs,
                await PublishFeedsAsync(context, result, activeTypes, standaloneCarbs, intake => intake.Timestamp,
                    cancellationToken, GlookoConstants.Ssv2CarbsEventsPath));
            carbsLanded = carbsLanded && await RemoveDeletedDosesAsync(
                context, activeTypes, treatments.DeletedRows(carbsEvents, standaloneCarbs), cancellationToken);
            await CommitSsv2CursorsAsync(context, result, carbsLanded, GlookoConstants.Ssv2CarbsEventsPath);
        }

        // Notes — app-logged free-text notes (camelCase /api/v2/notes) → Note.
        if (activeTypes.Contains(SyncDataType.Notes))
        {
            var rawNotes = await FetchSsv2WithDeletionsAsync<GlookoNotePage, GlookoSsv2Note>(
                context,
                result,
                activeTypes,
                [SyncDataType.Notes],
                GlookoConstants.Ssv2NotesPath,
                p => p.Notes,
                context.NoteMapper.UnsettledFrom,
                incremental,
                batchStart);
            context.ClockCheck.Add("note timestamp", rawNotes, note => note.Timestamp);
            var notes = context.NoteMapper.MapSsv2Notes(rawNotes);
            await CommitSsv2CursorsAsync(context, result,
                Landed(activeTypes, SyncDataType.Notes, notes,
                    await PublishRecordTypeAsync(result, activeTypes,
                        notes, config, cancellationToken))
                && await RemoveDeletedTreatmentsAsync(
                    activeTypes, SyncDataType.Notes, context.NoteMapper.DeletedIds(rawNotes), cancellationToken),
                GlookoConstants.Ssv2NotesPath);
        }

        // Activities — two app-logged exercise sources mapped to Activity: exercises (seconds duration,
        // numeric intensity) and cgm/exercise_events (minutes duration, string intensity). Both normalize
        // to minutes. PublishRecordTypeAsync accumulates the count across the two sources.
        if (activeTypes.Contains(SyncDataType.Activity))
        {
            var rawExercises = await FetchSsv2WithDeletionsAsync<GlookoExercisePage, GlookoSsv2Exercise>(
                context,
                result,
                activeTypes,
                [SyncDataType.Activity],
                GlookoConstants.Ssv2ExercisesPath,
                p => p.Exercises,
                context.ActivityMapper.UnsettledFrom,
                incremental,
                batchStart);
            context.ClockCheck.Add("exercise timestamp", rawExercises, exercise => exercise.Timestamp);
            var exerciseActivities = context.ActivityMapper.MapSsv2Exercises(rawExercises);
            await CommitSsv2CursorsAsync(context, result,
                Landed(activeTypes, SyncDataType.Activity, exerciseActivities,
                    await PublishRecordTypeAsync(result, activeTypes,
                        exerciseActivities, config, cancellationToken))
                && await RemoveDeletedAsync(
                    activeTypes, SyncDataType.Activity, context.ActivityMapper.DeletedIds(rawExercises),
                    (publisher, ids) => publisher.Metadata.WithdrawActivitiesAsync(ConnectorSource, ids, cancellationToken)),
                GlookoConstants.Ssv2ExercisesPath);

            var rawExerciseEvents = await FetchSsv2WithDeletionsAsync<GlookoExerciseEventPage, GlookoSsv2ExerciseEvent>(
                context,
                result,
                activeTypes,
                [SyncDataType.Activity],
                GlookoConstants.Ssv2ExerciseEventsPath,
                p => p.ExerciseEvents,
                context.ActivityMapper.UnsettledFrom,
                incremental,
                batchStart);
            var exerciseEventActivities = context.ActivityMapper.MapSsv2ExerciseEvents(rawExerciseEvents);
            await CommitSsv2CursorsAsync(context, result,
                Landed(activeTypes, SyncDataType.Activity, exerciseEventActivities,
                    await PublishRecordTypeAsync(result, activeTypes,
                        exerciseEventActivities, config, cancellationToken))
                && await RemoveDeletedAsync(
                    activeTypes, SyncDataType.Activity, context.ActivityMapper.DeletedIds(rawExerciseEvents),
                    (publisher, ids) => publisher.Metadata.WithdrawActivitiesAsync(ConnectorSource, ids, cancellationToken)),
                GlookoConstants.Ssv2ExerciseEventsPath);

            // Biometric/health series — body weight, daily step counts, and resting heart rate. These map to
            // the Core BodyWeight/StepCount/HeartRate models (not V4), upserted by deterministic Id via the
            // Metadata publisher. Gated under Activity (the closest existing biometric gate; there is no
            // SyncDataType for weight/steps/HR), and not counted, since they would inflate the Activity count.

            // Body weight — two sources: manual/HealthKit (grams) + third-party/Validic (kilograms).
            var weights = await FetchSsv2WithDeletionsAsync<GlookoWeightPage, GlookoSsv2Weight>(
                context,
                result,
                activeTypes,
                [SyncDataType.Activity],
                GlookoConstants.Ssv2WeightsPath,
                p => p.Weights,
                context.BodyWeightMapper.UnsettledFrom,
                incremental,
                batchStart);
            var validicWeights = await FetchSsv2WithDeletionsAsync<GlookoValidicWeightPage, GlookoSsv2ValidicWeight>(
                context,
                result,
                activeTypes,
                [SyncDataType.Activity],
                GlookoConstants.Ssv2ValidicWeightsPath,
                p => p.Weights,
                context.BodyWeightMapper.UnsettledFrom,
                incremental,
                batchStart);

            context.ClockCheck.Add("weight timestamp", weights, weight => weight.Timestamp);
            context.ClockCheck.Add("third-party weight timestamp", validicWeights, weight => weight.Timestamp);
            var bodyWeights = context.BodyWeightMapper.MapSsv2Weights(weights);
            bodyWeights.AddRange(context.BodyWeightMapper.MapSsv2ValidicWeights(validicWeights));
            await CommitSsv2CursorsAsync(context, result,
                await PublishFeedAsync(
                    result, SyncDataType.Activity, bodyWeights, config, cancellationToken, counted: false)
                && await RemoveDeletedAsync(
                    activeTypes, SyncDataType.Activity, context.BodyWeightMapper.DeletedIds(weights, validicWeights),
                    (publisher, ids) => publisher.Metadata.WithdrawBodyWeightsAsync(ConnectorSource, ids, cancellationToken)),
                GlookoConstants.Ssv2WeightsPath, GlookoConstants.Ssv2ValidicWeightsPath);

            // Daily step counts — validic/routines (per-day total).
            var routines = await FetchSsv2WithDeletionsAsync<GlookoRoutinePage, GlookoSsv2Routine>(
                context,
                result,
                activeTypes,
                [SyncDataType.Activity],
                GlookoConstants.Ssv2RoutinesPath,
                p => p.Routines,
                context.StepCountMapper.UnsettledFrom,
                incremental,
                batchStart);
            context.ClockCheck.Add("steps timestamp", routines, routine => routine.Timestamp);
            var stepCounts = context.StepCountMapper.MapSsv2Routines(routines);
            await CommitSsv2CursorsAsync(context, result,
                await PublishFeedAsync(
                    result, SyncDataType.Activity, stepCounts, config, cancellationToken, counted: false)
                && await RemoveDeletedAsync(
                    activeTypes, SyncDataType.Activity, context.StepCountMapper.DeletedIds(routines),
                    (publisher, ids) => publisher.Metadata.WithdrawStepCountsAsync(ConnectorSource, ids, cancellationToken)),
                GlookoConstants.Ssv2RoutinesPath);

            // Resting heart rate — the only HR-bearing SSV2 source (validic/biometric_measurements);
            // most records carry other vitals and no HR, so the mapper skips those.
            var biometrics = await FetchSsv2WithDeletionsAsync<GlookoBiometricMeasurementPage, GlookoSsv2BiometricMeasurement>(
                context,
                result,
                activeTypes,
                [SyncDataType.Activity],
                GlookoConstants.Ssv2BiometricMeasurementsPath,
                p => p.BiometricMeasurements,
                context.HeartRateMapper.UnsettledFrom,
                incremental,
                batchStart);
            context.ClockCheck.Add("heart rate timestamp", biometrics, measurement => measurement.Timestamp);
            var heartRates = context.HeartRateMapper.MapSsv2BiometricMeasurements(biometrics);
            await CommitSsv2CursorsAsync(context, result,
                await PublishFeedAsync(
                    result, SyncDataType.Activity, heartRates, config, cancellationToken, counted: false)
                && await RemoveDeletedAsync(
                    activeTypes, SyncDataType.Activity, context.HeartRateMapper.DeletedIds(biometrics),
                    (publisher, ids) => publisher.Metadata.WithdrawHeartRatesAsync(ConnectorSource, ids, cancellationToken)),
                GlookoConstants.Ssv2BiometricMeasurementsPath);
        }

        // Device events — granular pumps/events feed (reservoir/site/cannula changes) plus pump alarms
        // (→ system events). Net-new for SSV2 vs the windowed batch path; the v3 path derives both from
        // its graph series. Both are reported under the DeviceEvents count, matching the v3 path.
        if (activeTypes.Contains(SyncDataType.DeviceEvents))
        {
            var pumpEvents = await FetchSsv2WithDeletionsAsync<GlookoPumpEventPage, GlookoPumpEvent>(
                context,
                result,
                activeTypes,
                [SyncDataType.DeviceEvents],
                GlookoConstants.Ssv2PumpEventsPath,
                p => p.Events,
                context.PumpEventMapper.UnsettledFrom,
                incremental,
                batchStart);
            var deviceEvents = context.PumpEventMapper.TransformPumpEventsToDeviceEvents(pumpEvents);
            await CommitSsv2CursorsAsync(context, result,
                await PublishFeedAsync(result, SyncDataType.DeviceEvents, deviceEvents, config, cancellationToken)
                && await RemoveDeletedTreatmentsAsync(
                    activeTypes, SyncDataType.DeviceEvents, context.PumpEventMapper.DeletedIds(pumpEvents), cancellationToken),
                GlookoConstants.Ssv2PumpEventsPath);

            var alarms = await FetchSsv2WithDeletionsAsync<GlookoSsv2AlarmPage, GlookoSsv2Alarm>(
                context,
                result,
                activeTypes,
                [SyncDataType.DeviceEvents],
                GlookoConstants.Ssv2AlarmsPath,
                p => p.Alarms,
                context.SystemEventMapper.UnsettledFrom,
                incremental,
                batchStart);
            var systemEvents = context.SystemEventMapper.TransformSsv2AlarmsToSystemEvents(alarms);
            await CommitSsv2CursorsAsync(context, result,
                await PublishFeedAsync(result, SyncDataType.DeviceEvents, systemEvents, config, cancellationToken)
                && await RemoveDeletedAsync(
                    activeTypes, SyncDataType.DeviceEvents, context.SystemEventMapper.DeletedIds(alarms),
                    (publisher, ids) => publisher.Metadata.WithdrawSystemEventsAsync(ConnectorSource, ids, cancellationToken)),
                GlookoConstants.Ssv2AlarmsPath);

            // Patient hardware inventory — the pumps / cgm_devices feeds map to PatientDevice (the user's
            // pump + CGM). Gated under DeviceEvents as the closest existing device gate (there is no
            // SyncDataType for hardware inventory). Upserted via IDevicePublisher.PublishPatientDevicesAsync
            // keyed on the mapper's deterministic Id, so re-syncs update in place.
            var pumpDevices = await FetchSsv2SafelyAsync<GlookoPumpDevicePage, GlookoSsv2Device>(
                context,
                GlookoConstants.Ssv2PumpsPath,
                result,
                activeTypes,
                [SyncDataType.DeviceEvents],
                p => p.Pumps,
                incremental,
                batchStart);
            var cgmDevices = await FetchSsv2SafelyAsync<GlookoCgmDevicePage, GlookoSsv2Device>(
                context,
                GlookoConstants.Ssv2CgmDevicesPath,
                result,
                activeTypes,
                [SyncDataType.DeviceEvents],
                p => p.CgmDevices,
                incremental,
                batchStart);

            var patientDevices = context.DeviceMapper.TransformPumpsToPatientDevices(pumpDevices);
            patientDevices.AddRange(context.DeviceMapper.TransformCgmDevicesToPatientDevices(cgmDevices));
            await CommitSsv2CursorsAsync(context, result,
                await PublishFeedAsync(
                    result, SyncDataType.DeviceEvents, patientDevices, config, cancellationToken, counted: false),
                GlookoConstants.Ssv2PumpsPath, GlookoConstants.Ssv2CgmDevicesPath);
        }

        // Profiles — SSV2-native source from pumps/settings (basal/bolus programs), replacing the v3
        // devices_and_settings call the windowed paths use. The current snapshot becomes one Nocturne
        // Profile. Unlike the v3 mapper there are no profile state spans here: pumps/settings exposes only
        // the current program set, not a historical active-profile timeline.
        if (activeTypes.Contains(SyncDataType.Profiles))
        {
            var settings = await FetchSsv2SafelyAsync<GlookoSsv2PumpSettingsPage, GlookoSsv2PumpSettings>(
                context,
                GlookoConstants.Ssv2PumpSettingsPath,
                result,
                activeTypes,
                [SyncDataType.Profiles],
                p => p.Settings,
                incremental,
                batchStart);

            context.ClockCheck.Add("pump settings pump_timestamp", settings, snapshot => snapshot.PumpTimestamp);

            var (ownerKnown, bareKeyOwner) = await ProfileBareKeyOwnerAsync(
                context.SettingsProfileMapper.MappedPump(settings), cancellationToken);
            var profileLanded = false;
            if (!ownerKnown)
                RecordFetchFailure(
                    result, SyncDataType.Profiles, activeTypes, failure: ConnectorSyncReason.PublishFailed);
            else
            {
                var profile = context.SettingsProfileMapper.TransformSettingsToProfile(settings, bareKeyOwner);
                var (profiles, unitKnown) = await StorableProfilesAsync(
                    result, activeTypes, profile is null ? [] : [profile], cancellationToken);
                // Settings in doubt are read again by the next run, or it would not say what is missing.
                profileLanded = profiles is not null
                    && await PublishFeedAsync(
                        result, SyncDataType.Profiles, profiles, config,
                        cancellationToken, detail: "from SSV2 pump settings")
                    && unitKnown;
            }
            await CommitSsv2CursorsAsync(context, result, profileLanded, GlookoConstants.Ssv2PumpSettingsPath);
        }

        // Last, since they have no cursor: what is counted after the last cursor belongs to no settled feed.
        if (activeTypes.Contains(SyncDataType.StateSpans))
            await SyncPumpModesAsync(context, from, incremental, activeTypes, result, cancellationToken);
    }

    /// <summary>
    ///     Pump-mode state spans (auto/manual/sleep/exercise/...) are the ONE thing with no SSV2 source
    ///     (confirmed by reverse-engineering the app: only aggregate mode % is exposed, never per-interval
    ///     spans), so this reads the mode series of the v3 graph (<see cref="ConstructV3PumpModeUrl"/>), in addition to
    ///     the basal-derived state spans of <see cref="MapAndPublishV2BatchAsync"/>.
    /// </summary>
    /// <remarks>
    ///     An incremental run reads the window its schedule names, as the windowed routes do
    ///     (<see cref="RunScheduledAsync"/>), so modes of a time without a good read, and modes a pump uploads late, are
    ///     read by the next lookback or walk. A backfill reads its range, and one from the first record the
    ///     registration's reach, since the graph needs a start.
    /// </remarks>
    private async Task SyncPumpModesAsync(
        GlookoSyncContext context, DateTime? from, bool incremental, HashSet<SyncDataType> activeTypes,
        SyncResult result, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var tier = GlookoWindowTier.FullWalk;
        if (incremental)
        {
            tier = context.PumpModeTier ??= await ResolveWindowTierAsync(PumpModeSchedule, now, cancellationToken);
            await RecordAttemptAsync(PumpModeSchedule, tier, now, cancellationToken);
            from = context.TimeMapper.ToGlookoTime(WindowStartOf(tier, now, context.Config)).AddDays(-1);
        }

        var chunks = DateChunker.ChunkNewestFirst(
            from ?? context.TimeMapper.ToGlookoTime(FullWalkStart(now)),
            context.TimeMapper.ToGlookoTime(now).AddDays(1), GlookoConstants.SyncChunkSize);
        foreach (var (chunkFrom, chunkTo) in chunks)
        {
            var modes = await FetchV3PumpModeGraphAsync(context, chunkFrom, chunkTo);
            if (modes is null)
            {
                context.OnlyPumpModesUnread = ReadEverything(result);
                RecordFetchFailure(result, SyncDataType.StateSpans, activeTypes);
                return;
            }

            var spans = context.StateSpanMapper.TransformV3PumpModeToStateSpans(modes);
            if (!await PublishFeedAsync(result, SyncDataType.StateSpans, spans, context.Config, cancellationToken))
                return;
            await RemoveUnrepeatedModesAsync(activeTypes, spans, cancellationToken);
        }

        if (incremental)
            await RecordReadAsync(PumpModeSchedule, tier, now, cancellationToken);
    }

    /// <summary>As the overload with a publish of its own, with the one of the route.</summary>
    private Task<bool> PublishFeedsAsync<T>(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes, List<T> records,
        Func<T, DateTime> at, CancellationToken cancellationToken, params string[] feeds) where T : class =>
        PublishFeedsAsync(context, result, activeTypes, records, at, cancellationToken, feeds, publish: null);

    /// <summary>
    ///     Publishes the records of <paramref name="feeds"/>. While one of them catches up
    ///     (<see cref="GlookoSyncContext.FeedsCatchingUp"/>), the records older than <see cref="LiveSpan"/> go as a
    ///     backfill, since they are no news to alerts, followers or Nightscout.
    /// </summary>
    /// <returns>As <see cref="BaseConnectorService{TConfig}.PublishRecordTypeAsync{T}"/>.</returns>
    private async Task<bool> PublishFeedsAsync<T>(
        GlookoSyncContext context, SyncResult result, HashSet<SyncDataType> activeTypes, List<T> records,
        Func<T, DateTime> at, CancellationToken cancellationToken, string[] feeds,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>>? publish) where T : class
    {
        var liveFrom = Clock.GetUtcNow().UtcDateTime - LiveSpan;
        var older = feeds.Any(context.FeedsCatchingUp.Contains) ? records.Where(record => at(record) < liveFrom).ToList() : [];
        if (older.Count == 0)
            return await PublishAsync(records, origin: null);

        var recent = records.Except(older).ToList();
        var olderLanded = await PublishAsync(older, WriteOrigin.Backfill);
        return (recent.Count == 0 || await PublishAsync(recent, origin: null)) && olderLanded;

        Task<bool> PublishAsync(List<T> part, WriteOrigin? origin) => PublishRecordTypeAsync(
            result, activeTypes, part, context.Config, cancellationToken, origin: origin, publish: publish);
    }

    /// <summary>
    ///     Publishes the records of a feed that shares its type with other feeds. A feed without records leaves the type
    ///     uncounted, and one whose publish fails fails the run.
    /// </summary>
    /// <param name="counted">Whether the records count as items of <paramref name="type"/>.</param>
    /// <returns>Whether the records were stored, or there were none.</returns>
    private async Task<bool> PublishFeedAsync<T>(
        SyncResult result, SyncDataType type, List<T> records, GlookoConnectorConfiguration config,
        CancellationToken cancellationToken, bool counted = true, string? detail = null) where T : class
    {
        records = records.FindAll(record => Stores(config, record));
        if (records.Count == 0)
            return true;

        var landed = await PublishApartAsync(records, config, origin: null, (part, origin) =>
            PublishByRouteAsync(part, config, cancellationToken, origin));
        if (counted || !landed)
            RecordPublishOutcome(result, type, records.Count, landed, detail);
        return landed;
    }

    /// <summary>
    ///     The pump whose profile documents keep the bare id (<see cref="GlookoProfileIds"/>): the recorded
    ///     owner, else <paramref name="pump"/>, recorded before anything is published. No owner when the run
    ///     maps no pump. <c>Known</c> is false when the store cannot say, and then the run publishes no
    ///     profile, since a guessed owner would key one pump's documents over another's.
    /// </summary>
    private async Task<(bool Known, string? Owner)> ProfileBareKeyOwnerAsync(string? pump, CancellationToken cancellationToken)
    {
        if (pump is null)
            return (true, null);

        try
        {
            return (true, await BareKeyOwnerAsync(pump, remember: true, cancellationToken));
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Could not read which pump owns the profile ids; publishing no profiles this run",
                ConnectorSource);
            return (false, null);
        }
    }

    /// <summary>
    ///     The glucose unit of the account, or null when Glooko does not give it. A request that can work at the next sync
    ///     throws, so that the settings wait for it.
    /// </summary>
    private async Task<GlucoseUnit?> GlucoseUnitAsync(GlookoSyncContext context)
    {
        if (string.IsNullOrEmpty(context.MeterUnits)
            && await FetchV3UserProfileAsync(context) is { } failure && !IsLastingRefusal(failure.SourceException))
            failure.Throw();
        return GlucoseUnits.Parse(context.MeterUnits);
    }

    /// <summary>
    ///     The profiles of <paramref name="mapped"/> to publish, without the sensitivities and targets whose unit is not
    ///     known (<see cref="GlookoProfileGlucose"/>), or null when the store cannot say which it holds, and whether the
    ///     unit of the newest is known. The run names the missing unit while it is not.
    /// </summary>
    /// <remarks>
    ///     A publish replaces the stored document, so one that lost them is published only when it is not stored: a unit
    ///     that Glooko leaves out once must not empty settings that were read with one.
    /// </remarks>
    private async Task<(List<Profile>? Profiles, bool UnitKnown)> StorableProfilesAsync(
        SyncResult result, HashSet<SyncDataType> activeTypes, List<Profile> mapped, CancellationToken cancellationToken)
    {
        var newest = mapped.MaxBy(profile => profile.Mills)?.Id;
        var (profiles, withoutGlucose) = GlookoProfileGlucose.KeepKnown(mapped);
        if (withoutGlucose.Count == 0)
            return (profiles, true);

        var stored = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (Publisher is { IsAvailable: true } publisher)
                stored.UnionWith((await publisher.Metadata.GetStoredBasalSchedulesAsync(
                        ConnectorSource, [.. profiles.SelectMany(profile => profile.Store.Keys)], cancellationToken))
                    .Select(schedule => schedule.LegacyId!));
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Could not read which pump settings are stored; publishing no profiles this run",
                ConnectorSource);
            RecordFetchFailure(result, SyncDataType.Profiles, activeTypes, failure: ConnectorSyncReason.PublishFailed);
            return (null, false);
        }

        var unitKnown = newest is null || !withoutGlucose.Contains(newest);
        if (!unitKnown)
            RecordNamedFailure(result, ConnectorSyncReason.GlookoSettingsUnitUnknown,
                "The glucose unit of the pump settings is not known, so Nocturne did not store the insulin sensitivities "
                + "and the glucose targets.");
        else
            _logger.LogInformation(
                "[{ConnectorSource}] Left the insulin sensitivities and glucose targets out of {Count} older pump settings whose unit is not known",
                ConnectorSource, withoutGlucose.Count);

        return ([.. profiles.Where(profile => !withoutGlucose.Contains(profile.Id!)
            || !profile.Store.Keys.Any(store => stored.Contains(LegacyIdCase.DocumentKey(profile.Id!, store))))], unitKnown);
    }

    /// <summary>
    ///     Fetches one SSV2 batch resource and returns its records as an array, or an empty array if the
    ///     fetch fails (reported and skipped, see <see cref="FetchSsv2SafelyAsync{TPage,TRecord}"/>).
    /// </summary>
    private async Task<TRecord[]> FetchSsv2BatchResourceAsync<TPage, TRecord>(
        GlookoSyncContext context,
        SyncResult result,
        HashSet<SyncDataType> activeTypes,
        SyncDataType[] dataTypes,
        string resource, Func<TPage, TRecord[]?> selectRecords, bool incremental, DateTime? startDate)
        where TPage : GlookoSsv2Page
        => (await FetchSsv2SafelyAsync<TPage, TRecord>(
            context, resource, result, activeTypes, dataTypes, selectRecords, incremental, startDate)).ToArray();

    /// <summary>
    ///     Fetches an SSV2 resource (<see cref="FetchSsv2Async{TPage,TRecord}"/>) and returns its records, or,
    ///     if Glooko's answer fails (<see cref="ConnectorFaults.IsSourceFailure"/>), records a fetch failure
    ///     against each of <paramref name="dataTypes"/> as the windowed batch path does and returns none, so
    ///     one failing feed costs its types and the pass still runs.
    /// </summary>
    /// <remarks>
    ///     The session check and the stored cursor are read before the fetch, outside what the failure
    ///     filter judges, so it only ever judges what Glooko sent: a missing session or a failure of the
    ///     store is not Glooko's, and fails the pass as the cursor's write does
    ///     (<see cref="CommitSsv2CursorsAsync"/>). The caller maps the records after this returns, for the
    ///     same reason.
    /// </remarks>
    /// <param name="resource">SSV2 resource path (e.g. <c>/api/v2/cgm/egvs</c>).</param>
    /// <param name="selectRecords">Projects a deserialized page to its record array.</param>
    /// <param name="incremental">When true, the scan resumes from the resource's stored cursor.</param>
    /// <param name="startDate">Optional clinical-time floor (fake-UTC), as for <see cref="FetchSsv2Async{TPage,TRecord}"/>.</param>
    private async Task<List<TRecord>> FetchSsv2SafelyAsync<TPage, TRecord>(
        GlookoSyncContext context,
        string resource,
        SyncResult result,
        HashSet<SyncDataType> activeTypes,
        SyncDataType[] dataTypes,
        Func<TPage, TRecord[]?> selectRecords,
        bool incremental,
        DateTime? startDate)
        where TPage : GlookoSsv2Page
    {
        EnsureAuthenticatedAndGetCode(context);
        if (context.SettledFeeds.Contains(resource))
        {
            ReportIfCutOff();
            return [];
        }

        string[] cursorKeys =
            [.. dataTypes.Where(activeTypes.Contains).Select(type => GlookoConstants.Ssv2CursorKey(resource, type)).Distinct()];
        // Records of a type that is switched off are read only to move its stored rows to a new zone.
        if (cursorKeys.Length == 0 && context.UnwalkedRecordZones is null)
            return [];

        var stored = incremental ? await StoredCursorAsync(context, resource, cursorKeys) : null;
        if (stored is not null)
            context.FeedsReadFromCursor.Add(resource);

        try
        {
            var records = await FetchSsv2Async<TPage, TRecord>(
                context, resource, selectRecords, incremental, startDate, stored, cursorKeys);
            // A feed that never held a record has no cursor, and would hold the records of the other feeds back as no news.
            if (records.Count == 0)
                context.FeedsCatchingUp.Remove(resource);
            ReportIfCutOff();
            return records;
        }
        // GlookoDataForbiddenException is left to propagate: a stale patient code fails every
        // resource, not just this one, so the pass's caller re-authenticates and retries rather than
        // degrading the whole run to "every feed returned nothing".
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] SSV2 fetch for {Resource} failed; continuing with the rest of the sync",
                ConnectorSource, resource);

            context.PendingSsv2Cursors.Remove(resource);
            context.FailedFeeds.Add(resource);
            foreach (var type in dataTypes)
                RecordFetchFailure(result, type, activeTypes, failure: FetchFailure.Of(ex));
            return [];
        }

        // The errors of a pass that starts again are dropped, so a settled feed reports its own again.
        void ReportIfCutOff()
        {
            if (context.CutOffFeeds.Contains(resource))
                RecordCutOff(result, activeTypes, dataTypes, ConnectorSyncReason.FetchFailed);
        }
    }

    /// <summary>
    ///     The oldest cursor under <paramref name="keys"/>, or null to read from the start because one is missing. While
    ///     the zones have not been walked it is no later than <see cref="GlookoConstants.Ssv2ZoneReread"/> ago, and that
    ///     time alone counts when there are no keys.
    /// </summary>
    private async Task<GlookoSsv2Cursor?> StoredCursorAsync(GlookoSyncContext context, string resource, string[] keys)
    {
        var cursors = new List<GlookoSsv2Cursor?>();
        foreach (var key in keys)
            cursors.Add(await VendorStateAsync<GlookoSsv2Cursor>(key, context.CancellationToken));
        if (cursors.Contains(null) || cursors.Distinct().Count() > 1)
            context.FeedsCatchingUp.Add(resource);
        if (cursors.Contains(null))
            return null;

        var reread = Clock.GetUtcNow().UtcDateTime - GlookoConstants.Ssv2ZoneReread;
        var oldest = cursors.MinBy(cursor => cursor!.LastUpdatedAt, StringComparer.Ordinal)
            ?? new GlookoSsv2Cursor(FormatSsv2Cursor(reread), GlookoConstants.Ssv2InitialLastGuid);
        return context.UnwalkedRecordZones is null ? oldest : NoLaterThan(oldest, reread);
    }

    private static GlookoSsv2Cursor NoLaterThan(GlookoSsv2Cursor cursor, DateTime utc) =>
        DateTime.TryParse(
            cursor.LastUpdatedAt, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
        && at <= utc
            ? cursor
            : new GlookoSsv2Cursor(FormatSsv2Cursor(utc), GlookoConstants.Ssv2InitialLastGuid);

    private static string ConstructSsv2Url(
        string resource, DateTime? startDate, string lastUpdatedAt, string lastGuid, bool withDeleted)
    {
        var deleted = withDeleted ? "true" : "false";
        var url = $"{resource}?lastUpdatedAt={lastUpdatedAt}"
                + $"&lastGuid={lastGuid}"
                + $"&limit={GlookoConstants.Ssv2PageSize}"
                + $"&sendSoftDeleted={deleted}&allDevicesFlag=true";

        if (startDate.HasValue)
            url += $"&startDate={IsoTimestamp.Format(startDate.Value)}";

        return url;
    }


    /// <summary>
    ///     Publishes a batch of CGM readings. While <see cref="GlookoSyncContext.UnwalkedGlucoseZones"/> is set, or
    ///     an SSV2 run reads <see cref="GlookoConstants.Ssv2ZoneReread"/> again, it can move months of
    ///     them (<see cref="BaseConnectorService{TConfig}.PublishOlderGlucoseSilentlyAsync"/>).
    /// </summary>
    /// <returns>Whether every reading reached the tenant.</returns>
    private async Task<bool> PublishSensorGlucoseAsync(
        GlookoSyncContext context, List<SensorGlucose> readings, SyncResult result,
        HashSet<SyncDataType> activeTypes, CancellationToken cancellationToken)
    {
        var mayMove = context.UnwalkedGlucoseZones is not null
            || (context.Config.UseSsv2Sync && context.UnwalkedRecordZones is not null);
        if (!mayMove || !activeTypes.Contains(SyncDataType.Glucose))
            return await PublishRecordTypeAsync(result, activeTypes, readings, context.Config, cancellationToken);

        return await PublishOlderGlucoseSilentlyAsync(result, activeTypes, readings, context.Config, cancellationToken);
    }

    private static void CheckRepeatedHour(GlookoRepeatedHourCheck check, GlookoBatchData batch)
    {
        check.Add(
            "CGM readings", batch.Readings?.Where(reading => reading?.SoftDeleted != true),
            reading => GlookoTimeMapper.ParseUtc(reading.Timestamp), reading => reading.SyncTimestamp);
        check.Add(
            "boluses", batch.NormalBoluses?.Where(bolus => bolus?.SoftDeleted != true),
            bolus => GlookoTimeMapper.ParseUtc(string.IsNullOrWhiteSpace(bolus.PumpTimestamp) ? bolus.Timestamp : bolus.PumpTimestamp),
            bolus => bolus.SyncTimestamp);
        check.Add(
            "scheduled basals", batch.ScheduledBasals?.Where(basal => basal?.SoftDeleted != true),
            basal => GlookoTimeMapper.BasalTimes(basal.Timestamp, basal.PumpTimestamp)?.Start);
        check.Add(
            "meter readings", batch.MeterReadings?.Where(reading => reading?.SoftDeleted != true),
            reading => GlookoTimeMapper.ParseUtc(reading.Timestamp));
    }

    private static void CheckRepeatedHour(GlookoRepeatedHourCheck check, GlookoV3GraphResponse graph)
    {
        if (graph.Series is not { } series)
            return;

        AddSeries("cgmHigh", series.CgmHigh?.Where(reading => reading?.Calculated != true));
        AddSeries("cgmNormal", series.CgmNormal?.Where(reading => reading?.Calculated != true));
        AddSeries("cgmLow", series.CgmLow?.Where(reading => reading?.Calculated != true));
        AddSeries("automaticBolus", series.AutomaticBolus);
        AddSeries("deliveredBolus", series.DeliveredBolus);
        AddSeries("scheduledBasal", series.ScheduledBasal);
        AddSeries("pumpAlarm", series.PumpAlarm);

        void AddSeries<T>(string name, IEnumerable<T?>? points) where T : GlookoV3DataPointBase =>
            check.Add(
                $"{name} series", points, point => DateTimeOffset.FromUnixTimeSeconds(point.X).UtcDateTime, otherOf: point => point.Timestamp);
    }

    /// <summary>
    ///     Fetches user profile from v3 API to get meter units and the account's home timezone.
    /// </summary>
    /// <returns>
    ///     The failure when Glooko could not answer, for the caller to judge whether the run can do without
    ///     the profile. An expired session throws.
    /// </returns>
    /// <exception cref="GlookoOtherPatientException">The signed-in user is not the current patient.</exception>
    private async Task<ExceptionDispatchInfo?> FetchV3UserProfileAsync(GlookoSyncContext context)
    {
        try
        {
            EnsureAuthenticatedAndGetCode(context);

            var result = await FetchFromGlookoEndpoint(context, GlookoConstants.V3UsersPath);
            if (!result.HasValue) return null;

            var profile = JsonSerializer.Deserialize<GlookoV3UsersResponse>(result.Value.GetRawText());
            if (context.Config.UseV3Api && profile?.PatientIsAnotherPerson == true)
                throw new GlookoOtherPatientException();

            if (profile?.Account is { } account)
            {
                context.MeterUnits = account.MeterUnits ?? account.Preference?.MeterUnits;
                context.Timezone = account.Timezone;
                _logger.LogInformation("[{ConnectorSource}] User profile loaded. MeterUnits: {Units}, Timezone: {Timezone}",
                    ConnectorSource, context.MeterUnits ?? "(none)", context.Timezone ?? "(none)");
            }

            return null;
        }
        catch (Exception ex) when (ex is GlookoDataForbiddenException || ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
        {
            _logger.LogError(ex, "Error fetching Glooko v3 user profile");
            return ExceptionDispatchInfo.Capture(ex);
        }
    }

    /// <summary>
    ///     Builds and installs the tenant's timezone timeline on the shared time mapper for this sync.
    ///     For V3 accounts it fetches the profile (capturing the home zone and meter units in one call)
    ///     and seeds the timeline origin from that zone on first sync. When no timezone service is wired,
    ///     conversion uses the static offset.
    /// </summary>
    /// <remarks>
    ///     A record's time is read by the zone history entry covering it, then the measured device clock,
    ///     then the static offset when one is set, then the profile's zones (<see cref="ProfileZonesAsync"/>).
    ///     A zone that cannot be read fails the run, since records read without it would be stored at the wrong
    ///     hour. An account profile Glooko refuses for good does not, when the tenant's profile names a zone.
    /// </remarks>
    /// <param name="signedInAgain">
    ///     Whether the run already signed in again. A refused account profile is worth one new sign-in, and only
    ///     when no other zone is known: with one, a session that has gone stale is refused at the next request.
    /// </param>
    private async Task ConfigureTimezoneTimelineAsync(
        GlookoSyncContext context, bool signedInAgain, CancellationToken cancellationToken)
    {
        if (_timezoneTimelineService is null)
            return;

        var offset = TenantZone.FixedOffset(context.Config.TimezoneOffset);

        var profileFailure = context.Config.UseV3Api && string.IsNullOrEmpty(context.MeterUnits)
            ? await FetchV3UserProfileAsync(context)
            : null;

        if (!string.IsNullOrWhiteSpace(context.Timezone))
            await _timezoneTimelineService.EnsureOriginAsync(context.Timezone, cancellationToken);

        // Gather device-clock evidence before building the resolver so a confirmed deviation
        // corrects the records this very sync is about to map.
        var segments = await ObserveDeviceClockAsync(context, cancellationToken);

        var entries = await _timezoneTimelineService.GetTimelineAsync(cancellationToken);
        var history = new TimezoneTimeline(entries);
        if (offset != TimeSpan.Zero || history.HasEntries)
            profileFailure = null;
        if (profileFailure is not null && !IsLastingRefusal(profileFailure.SourceException))
            profileFailure.Throw();

        var tenantZone = new TenantZone(history, null);
        IReadOnlyList<ConnectorProfileZone> profileZones = [];
        IReadOnlyList<ConnectorProfileZone> rowZones = [];
        var mayHoldOtherHours = true;
        if (offset == TimeSpan.Zero && !tenantZone.LeavesTimesUncovered)
        {
            (rowZones, mayHoldOtherHours) = await ZonesOfFullHistoryAsync(entries, cancellationToken);
        }
        else if (offset == TimeSpan.Zero)
        {
            var profile = await TenantZone.ReadAsync(null, _therapySettings, cancellationToken);
            rowZones = profileZones = await ProfileZonesAsync(profile.ProfileZone, cancellationToken);
            if (profileZones.Count > 0)
            {
                tenantZone = tenantZone with { ZoneId = profileZones[^1].Zone };
            }
            else if (profileFailure is not null)
            {
                if (!signedInAgain && profileFailure.SourceException is GlookoSessionRejectedException)
                    profileFailure.Throw();
                throw new TimeZoneFailureException(
                    ConnectorSyncReason.GlookoTimeZoneUnknown,
                    "Glooko did not give the time zone of this account. "
                    + "Set the time zone in the profile settings, then sync again.",
                    profileFailure.SourceException);
            }
            else
            {
                _logger.LogWarning(
                    "[{ConnectorSource}] No time zone covers some Glooko times; reading them as UTC", ConnectorSource);
            }
        }

        context.TimeMapper.UseTimeline(new TimezoneTimeline(
            entries, context.Config.TimezoneOffset, segments, ConnectorProfileZone.EntriesOf(profileZones)));

        var now = Clock.GetUtcNow().UtcDateTime;
        var inUse = offset != TimeSpan.Zero && history.ZoneAt(now) is null
            ? ConnectorTimeZone.OfOffset(offset)
            : tenantZone.InUseAt(now);
        await RememberTimeZoneAsync(inUse, cancellationToken);
        context.UnwalkedGlucoseZones = WalksStoredGlucose(context.Config)
            ? await UnwalkedAsync(
                GlookoConstants.GlucoseWalkZonesKey, rowZones, mayHoldOtherHours, cancellationToken)
            : null;
        context.UnwalkedRecordZones = await UnwalkedAsync(
            RecordWalkKey(context.Config), rowZones, mayHoldOtherHours, cancellationToken);
        MovesStoredRecords = context.UnwalkedRecordZones is not null;

        _logger.LogInformation(
            "[{ConnectorSource}] Timezone timeline configured (entries present: {HasEntries}, home zone: {Zone}, "
            + "zone in use: {ZoneInUse}, derived clock segments: {SegmentCount})",
            ConnectorSource, history.HasEntries, context.Timezone ?? "(none)", inUse.Id, segments.Count);
    }

    /// <summary>
    ///     The zone a history that covers all time starts in, for the rows stored before it did. An entry seeded
    ///     from an account profile replaces the connector's own list of zones, and leaves the stored rows at the
    ///     hours of that list. When the list holds that one zone alone, it is the list itself.
    /// </summary>
    /// <returns>The zones, and whether the connector ever kept a list of its own.</returns>
    private async Task<(IReadOnlyList<ConnectorProfileZone> Zones, bool Listed)> ZonesOfFullHistoryAsync(
        IReadOnlyList<TimezoneTimelineEntry> entries, CancellationToken cancellationToken)
    {
        var origin = entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Timezone)).MinBy(entry => entry.EffectiveFrom)!;
        var stored = await VendorStateAsync<JsonNode>(ConnectorVendorStateKeys.ProfileZones, cancellationToken);
        return ConnectorProfileZone.TryReadList(stored, out var zones) && zones.Count == 1 && zones[0].Zone == origin.Timezone
            ? (zones, true)
            : ([new ConnectorProfileZone(origin.Timezone, origin.CreatedAt ?? DateTime.MinValue)], stored is not null);
    }

    /// <summary>
    ///     The profile zones Glooko's times are read in where the zone history covers none, with
    ///     <paramref name="current"/> added when it differs from the last one. The store failing, or a list that
    ///     does not read, fails the run as an unreadable zone does.
    /// </summary>
    private async Task<IReadOnlyList<ConnectorProfileZone>> ProfileZonesAsync(
        TimeZoneInfo? current, CancellationToken cancellationToken)
    {
        if (!ConnectorProfileZone.TryReadList(
                await VendorStateAsync<JsonNode>(ConnectorVendorStateKeys.ProfileZones, cancellationToken), out var zones))
            throw new TimeZoneFailureException(
                ConnectorSyncReason.GlookoTimeZonesUnreadable,
                "Nocturne could not read the time zones that it keeps for Glooko, so it stored no data. "
                + "To correct this, delete the Glooko data and allow the re-import.");

        if (current is null)
            return zones;

        var id = TimeZoneHelper.ToIanaIdOrNull(current.Id) ?? current.Id;
        if (zones.Count > 0 && zones[^1].Zone == id)
            return zones;

        zones = [.. zones, new ConnectorProfileZone(id, Clock.GetUtcNow().UtcDateTime)];
        await SetVendorStateAsync(ConnectorVendorStateKeys.ProfileZones, zones, cancellationToken);
        return zones;
    }

    /// <summary>A failure to find the zone of Glooko's times that a person can correct.</summary>
    private sealed class TimeZoneFailureException(ConnectorSyncReason reason, string message, Exception? inner = null)
        : InvalidOperationException(message, inner), INamesSyncReason
    {
        public ConnectorSyncReason Reason { get; } = reason;
    }

    /// <summary>
    ///     Whether Glooko will refuse the same request again. A server error, a rate limit and a request that
    ///     got no answer pass.
    /// </summary>
    private static bool IsLastingRefusal(Exception ex) =>
        ex is GlookoDataForbiddenException or JsonException
        || (ex is HttpRequestException { StatusCode: { } status }
            && (int)status is >= 400 and < 500
            && status is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests));

    /// <summary>
    ///     Whether scheduled walks read stored CGM readings again: SSV2 reads on from its cursor, and the V3 graph
    ///     serves readings only when the backfill is switched on.
    /// </summary>
    private static bool WalksStoredGlucose(GlookoConnectorConfiguration config) =>
        !config.UseSsv2Sync && (!config.UseV3Api || config.V3IncludeCgmBackfill);

    /// <summary>
    ///     <paramref name="zones"/>, or null when there are none or the walk recorded under <paramref name="key"/>
    ///     read the stored rows in them. A zone added since that walk applies from its own moment on, so it moves
    ///     no stored row.
    /// </summary>
    /// <param name="mayHoldOtherHours">
    ///     Whether stored rows may be at the hours of another zone although no walk is recorded.
    /// </param>
    private async Task<IReadOnlyList<ConnectorProfileZone>?> UnwalkedAsync(
        string key, IReadOnlyList<ConnectorProfileZone> zones, bool mayHoldOtherHours, CancellationToken cancellationToken)
    {
        if (zones.Count == 0)
            return null;

        var walked = await ReadStateBestEffortAsync(
            $"read the time zones of the last walk ({key})",
            null,
            () => VendorStateAsync<List<ConnectorProfileZone>>(key, cancellationToken),
            cancellationToken);
        if (walked is not { Count: > 0 })
            return mayHoldOtherHours ? zones : null;
        return zones.Take(walked.Count).SequenceEqual(walked) ? null : zones;
    }

    /// <summary>
    ///     Connector id device-clock evidence is scoped under — a derived correction must never leak
    ///     into another connector's conversion. Matches the sync-service id used elsewhere.
    /// </summary>
    private const string ClockConnectorId = "glooko";

    /// <summary>How far back the per-sync clock probe reads recent uploads.</summary>
    private static readonly TimeSpan ClockProbeLookback = TimeSpan.FromHours(48);

    /// <summary>
    ///     Gathers device-clock evidence for this sync: the account's profile offset (the phone app
    ///     writes the device's real offset to the vendor profile when it drifts) plus upload-batch
    ///     derivations over recent CGM and bolus records, whose server-side <c>syncTimestamp</c> is
    ///     real UTC while their clinical timestamps carry the device wall clock. Evidence is always
    ///     recorded; the derived segments are returned for the resolver only when the tenant has
    ///     enabled automatic correction. When the evidence cannot be gathered, the segments of the
    ///     evidence already stored are, and the run fails only when those cannot be read either.
    /// </summary>
    private async Task<IReadOnlyList<DeviceClockSegment>> ObserveDeviceClockAsync(
        GlookoSyncContext context, CancellationToken cancellationToken)
    {
        if (_deviceClockService is null)
            return [];

        try
        {
            var observations = new List<DeviceClockObservation>();

            // The user record itself rarely changes, so read it from the epoch rather than a window.
            var users = await FetchClockPageAsync<GlookoSsv2UsersPage>(
                context, GlookoConstants.V2UsersPath, DateTime.UnixEpoch);

            // SSV2 answers for the session account, not for a ?patient= code. On a linked account
            // (caregiver session, re-linked source) that is a different person, and their phone's
            // clock must never become evidence about the patient's data.
            var sessionUser = users?.Users?.FirstOrDefault(u => !u.SoftDeleted);
            if (sessionUser?.GlookoCode is { Length: > 0 } sessionCode
                && context.PatientCode is { Length: > 0 } patientCode
                && !string.Equals(sessionCode, patientCode, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "[{ConnectorSource}] Session account is not the patient; skipping device clock evidence",
                    ConnectorSource);
                return [];
            }

            if (GlookoDeviceClockMapper.MapProfileObservation(users?.Users, ClockConnectorId) is { } profile)
                observations.Add(profile);

            var since = Clock.GetUtcNow().UtcDateTime - ClockProbeLookback;
            var egvs = await FetchClockPageAsync<GlookoEgvPage>(context, GlookoConstants.Ssv2EgvsPath, since);
            var boluses = await FetchClockPageAsync<GlookoNormalBolusPage>(
                context, GlookoConstants.NormalBolusesPath, since);
            observations.AddRange(
                GlookoDeviceClockMapper.MapUploadBatches(ClockConnectorId, egvs?.Egvs, boluses?.NormalBoluses));

            // A tenant with no stored evidence gets a one-time historical scan, so deviations that
            // predate this feature (the whole point of re-correction) are discoverable at all. Bolus
            // records are sparse enough to page through the full retention window; CGM history is not,
            // so old windows carry bound-only evidence.
            if ((await _deviceClockService.GetObservationsAsync(ClockConnectorId, cancellationToken)).Count == 0)
                observations.AddRange(await ScanHistoricalBolusClocksAsync(context, cancellationToken));

            var segments = await _deviceClockService.RecordObservationsAsync(
                ClockConnectorId,
                observations,
                context.Config.TimezoneOffset,
                context.Config.AutoClockCorrection,
                cancellationToken);

            return context.Config.AutoClockCorrection ? segments : [];
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Device clock observation failed; using the evidence already stored", ConnectorSource);
            return context.Config.AutoClockCorrection
                ? await _deviceClockService.GetSegmentsAsync(
                    ClockConnectorId, context.Config.TimezoneOffset, cancellationToken)
                : [];
        }
    }

    /// <summary>
    ///     Fetches a single SSV2 cursor page for the clock probe. The cursor's <c>lastUpdatedAt</c> is
    ///     real UTC (server-side), so a wall-clock offset can never clip the window.
    /// </summary>
    private Task<T?> FetchClockPageAsync<T>(GlookoSyncContext context, string path, DateTime sinceUtc)
        where T : GlookoSsv2Page =>
        FetchClockPageAsync<T>(context, path, FormatSsv2Cursor(sinceUtc), GlookoConstants.Ssv2InitialLastGuid);

    private async Task<T?> FetchClockPageAsync<T>(
        GlookoSyncContext context, string path, string cursor, string guid)
        where T : GlookoSsv2Page
    {
        var result = await FetchFromGlookoEndpoint(context, ConstructSsv2Url(path, null, cursor, guid, withDeleted: false));
        if (!result.HasValue)
            return null;

        return JsonSerializer.Deserialize<T>(result.Value.GetRawText());
    }

    private static string FormatSsv2Cursor(DateTime utc) => IsoTimestamp.Format(utc);

    /// <summary>Page budget for the one-time historical scan: 12 × 500 boluses ≈ years of pump use.</summary>
    private const int HistoricalScanMaxPages = 12;

    private async Task<IReadOnlyList<DeviceClockObservation>> ScanHistoricalBolusClocksAsync(
        GlookoSyncContext context, CancellationToken cancellationToken)
    {
        var records = new List<GlookoBolus>();
        var cursor = FormatSsv2Cursor(Clock.GetUtcNow().UtcDateTime - TimeSpan.FromDays(IDeviceClockService.RetentionDays));
        var guid = GlookoConstants.Ssv2InitialLastGuid;

        for (var page = 0; page < HistoricalScanMaxPages; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var result = await FetchClockPageAsync<GlookoNormalBolusPage>(
                context, GlookoConstants.NormalBolusesPath, cursor, guid);
            if (result?.NormalBoluses is not { Length: > 0 } boluses)
                break;

            records.AddRange(boluses);

            var stalled = result.LastUpdatedAt == cursor && result.LastGuid == guid;
            if (result.LastPage == true || string.IsNullOrEmpty(result.LastUpdatedAt) || stalled)
                break;

            cursor = result.LastUpdatedAt;
            guid = result.LastGuid ?? GlookoConstants.Ssv2InitialLastGuid;
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Historical clock scan read {Count} bolus records", ConnectorSource, records.Count);

        // Mapping once over the full set keeps upload batches whole across page boundaries.
        return GlookoDeviceClockMapper.MapUploadBatches(ClockConnectorId, null, records.ToArray());
    }

    /// <summary>
    ///     Fetches data from v3 graph/data API — single call for all data types.
    /// </summary>
    private async Task<GlookoV3GraphResponse?> FetchV3GraphDataAsync(
        GlookoSyncContext context, DateTime fromDate, DateTime toDate)
    {
        try
        {
            var patientCode = EnsureAuthenticatedAndGetCode(context);
            if (patientCode == null) return null;

            if (string.IsNullOrEmpty(context.MeterUnits)) await FetchV3UserProfileAsync(context);

            var url = ConstructV3GraphUrl(context, fromDate, toDate);
            _logger.LogInformation("[{ConnectorSource}] Fetching v3 graph data from {StartDate:yyyy-MM-dd} to {EndDate:yyyy-MM-dd}",
                ConnectorSource, fromDate, toDate);

            var result = await FetchFromGlookoEndpointWithRetry(context, url);
            if (!result.HasValue) return null;

            var graphData = JsonSerializer.Deserialize<GlookoV3GraphResponse>(result.Value.GetRawText());

            if (graphData?.Series != null)
            {
                var s = graphData.Series;
                _logger.LogInformation(
                    "[{ConnectorSource}] Fetched v3 graph data: "
                    + "Cgm={Cgm}, Bg={Bg}, "
                    + "DeliveredBolus={DeliveredBolus}, AutomaticBolus={AutoBolus}, InjectionBolus={InjectionBolus}, "
                    + "GkInsulinBasal={GkBasal}, GkInsulinBolus={GkBolus}, "
                    + "CarbAll={Carbs}, "
                    + "ScheduledBasal={SchedBasal}, TemporaryBasal={TempBasal}, SuspendBasal={Suspend}, LgsPlgs={LgsPlgs}, "
                    + "PumpAlarm={Alarms}, ReservoirChange={Reservoir}, SetSiteChange={SetSite}, "
                    + "CgmSensorChange={SensorChange}, ProfileChange={Profile}",
                    ConnectorSource,
                    (s.CgmHigh?.Length ?? 0) + (s.CgmNormal?.Length ?? 0) + (s.CgmLow?.Length ?? 0),
                    (s.BgHigh?.Length ?? 0) + (s.BgNormal?.Length ?? 0) + (s.BgLow?.Length ?? 0),
                    s.DeliveredBolus?.Length ?? 0,
                    s.AutomaticBolus?.Length ?? 0,
                    s.InjectionBolus?.Length ?? 0,
                    s.GkInsulinBasal?.Length ?? 0,
                    s.GkInsulinBolus?.Length ?? 0,
                    s.CarbAll?.Length ?? 0,
                    s.ScheduledBasal?.Length ?? 0,
                    s.TemporaryBasal?.Length ?? 0,
                    s.SuspendBasal?.Length ?? 0,
                    s.LgsPlgs?.Length ?? 0,
                    s.PumpAlarm?.Length ?? 0,
                    s.ReservoirChange?.Length ?? 0,
                    s.SetSiteChange?.Length ?? 0,
                    s.CgmSensorChange?.Length ?? 0,
                    s.ProfileChange?.Length ?? 0);
            }

            return graphData;
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
        {
            _logger.LogError(ex, "Error fetching Glooko v3 graph data");
            NoteRequestFailure(FetchFailure.Of(ex));
            return null;
        }
    }

    /// <summary>
    ///     Fetches pump device settings from the v3 devices_and_settings API.
    /// </summary>
    private async Task<GlookoV3DeviceSettingsResponse?> FetchV3DeviceSettingsAsync(GlookoSyncContext context)
    {
        try
        {
            var patientCode = EnsureAuthenticatedAndGetCode(context);
            if (patientCode == null) return null;

            var url = $"{GlookoConstants.V3DeviceSettingsPath}?patient={patientCode}";
            _logger.LogInformation("[{ConnectorSource}] Fetching device settings from v3 API", ConnectorSource);

            var result = await FetchFromGlookoEndpointWithRetry(context, url);
            if (!result.HasValue) return null;

            var settings = JsonSerializer.Deserialize<GlookoV3DeviceSettingsResponse>(result.Value.GetRawText());

            var pumpCount = settings?.DeviceSettings?.Pumps?.Count ?? 0;
            var snapshotCount = settings?.DeviceSettings?.Pumps?.Values.Sum(p => p?.Count ?? 0) ?? 0;

            _logger.LogInformation("[{ConnectorSource}] Fetched device settings: {PumpCount} pumps, {SnapshotCount} settings snapshots",
                ConnectorSource, pumpCount, snapshotCount);

            return settings;
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
        {
            _logger.LogError(ex, "Error fetching Glooko v3 device settings");
            NoteRequestFailure(FetchFailure.Of(ex));
            return null;
        }
    }

    /// <summary>
    ///     Fetches rich history data from the v3 users/summary/histories API.
    ///     Contains meals with per-food nutritional data, medications, exercises, etc.
    /// </summary>
    private async Task<GlookoV3HistoriesResponse?> FetchV3HistoriesAsync(
        GlookoSyncContext context, DateTime fromDate, DateTime toDate)
    {
        try
        {
            var patientCode = EnsureAuthenticatedAndGetCode(context);
            if (patientCode == null) return null;

            var url = $"{GlookoConstants.V3HistoriesPath}?patient={patientCode}"
                    + $"&startDate={IsoTimestamp.Format(fromDate)}"
                    + $"&endDate={IsoTimestamp.Format(toDate)}";

            _logger.LogInformation("[{ConnectorSource}] Fetching v3 histories from {StartDate:yyyy-MM-dd} to {EndDate:yyyy-MM-dd}",
                ConnectorSource, fromDate, toDate);

            var result = await FetchFromGlookoEndpointWithRetry(context, url);
            if (!result.HasValue) return null;

            var historiesData = JsonSerializer.Deserialize<GlookoV3HistoriesResponse>(result.Value.GetRawText());
            if (historiesData?.Histories is null)
            {
                // Taken as unread: an empty series of the graph comes as an empty list, so an empty history should too.
                _logger.LogWarning("[{ConnectorSource}] The Glooko histories answer has no list of entries", ConnectorSource);
                return null;
            }

            var entryCount = historiesData.Histories.Length;
            var meals = GlookoV4TreatmentMapper.ExtractMeals(historiesData).ToList();
            var mealCount = meals.Count;
            var foodCount = meals.Sum(m => m.Foods?.Length ?? 0);
            var mealsWithCarbs = meals.Count(m => (m.Carbs ?? 0) > 0);

            _logger.LogInformation(
                "[{ConnectorSource}] Fetched v3 histories: {EntryCount} entries, {MealCount} meals ({MealsWithCarbs} with carbs), {FoodCount} food items",
                ConnectorSource, entryCount, mealCount, mealsWithCarbs, foodCount);

            return historiesData;
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, context.CancellationToken))
        {
            _logger.LogError(ex, "Error fetching Glooko v3 histories");
            NoteRequestFailure(FetchFailure.Of(ex));
            return null;
        }
    }

}
