using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.NocturneRemote.Services;

/// <summary>
///     Connector service that pulls data from a remote Nocturne V4 instance.
///     Uses direct grant bearer token authentication and the V4 paginated API.
/// </summary>
public partial class NocturneRemoteConnectorService : BaseConnectorService<NocturneRemoteConnectorConfiguration>
{
    private readonly RecordLookups _lookups;
    private readonly ITenantAccessor _tenant;
    private string? _resolvedBaseUrl;
    private Dictionary<string, string>? _authHeaders;
    private bool _glucoseRefused;

    /// <summary>The ids of the foods this run read from the remote.</summary>
    private IReadOnlyList<string> _remoteFoods = [];

    /// <summary>What the records of this run refer to (<see cref="CopyInsulinsAsync"/>, <see cref="CopyDevicesAsync"/>).</summary>
    private PatientLinks _links = PatientLinks.None;

    public NocturneRemoteConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<NocturneRemoteConnectorConfiguration> serverResolver,
        ILogger<NocturneRemoteConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        RecordLookups lookups,
        ITenantAccessor tenant,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, timeProvider, publisher)
    {
        _lookups = lookups;
        _tenant = tenant;
    }

    public override string ServiceName => "Nocturne Remote";

    /// <summary>
    ///     The remote is another Nocturne instance, so a type with nothing stored takes everything
    ///     it holds.
    /// </summary>
    protected override DateTime? InitialSyncFloor => null;

    /// <summary>
    ///     Resolves the run's base URL and bearer header, then asks the remote whether it accepts the
    ///     credential. Answers with the result that ends the run, or null for a run that may proceed.
    /// </summary>
    /// <remarks>
    ///     The question is put to a data endpoint, so of the answers it can get only a 401 is this
    ///     connector's to report: a 403 is a grant the tenant scoped deliberately, and any other
    ///     status is that endpoint being unwell. Failing the run on either sends the tenant to
    ///     re-authorize a credential that was never the problem and costs them every other type; both
    ///     are left to the per-type crawls, which reach the same endpoint under the tenant's retry
    ///     budget and scope the failure to the types that asked for it.
    ///     <para>
    ///     A remote that answers nothing at all is neither, and is not per-endpoint either: every
    ///     enabled type reads the same silent host, so there is nothing for a crawl to scope and each
    ///     of them would spend the client's whole timeout rediscovering it. That ends the run here
    ///     instead, under its own message rather than the credential's.
    ///     </para>
    ///     <para>
    ///     One attempt, not the tenant's budget: a 401 is terminal in
    ///     <see cref="BaseConnectorService{TConfig}.ExecuteWithRetryAsync{T}"/> and never retried, and
    ///     every other answer proceeds regardless, so a second attempt cannot change what this
    ///     returns — it can only spend another request on a remote already known to be unwell.
    ///     </para>
    /// </remarks>
    private async Task<SyncResult?> AuthenticateWithConfigAsync(
        NocturneRemoteConnectorConfiguration config,
        CancellationToken cancellationToken)
    {
        ResolveConfiguration(config);

        // Captured as in FetchOrFailAsync, and for the same reason: the retry loop answers with
        // nothing rather than with the status it ended on.
        HttpStatusCode? answered = null;
        string? transportFailure = null;

        try
        {
            await ExecuteWithRetryAsync<HttpStatusCode>(
                async () =>
                {
                    try
                    {
                        var response = await GetWithHeadersAsync(
                            BuildAbsoluteUrl($"{NocturneRemoteConstants.SensorGlucose}?limit=1"),
                            _authHeaders,
                            cancellationToken);

                        answered = response.StatusCode;

                        if (!response.IsSuccessStatusCode)
                            throw new HttpRequestException(
                                $"HTTP {(int)response.StatusCode} {response.StatusCode}: " +
                                await ReadFailureBodyAsync(response, config, cancellationToken),
                                null,
                                response.StatusCode);

                        return response.StatusCode;
                    }
                    catch (Exception ex) when (IsTransportFailure(ex))
                    {
                        transportFailure = DescribeTransportFailure(ex);
                        throw;
                    }
                },
                maxRetries: 1,
                operationName: "auth check",
                cancellationToken: cancellationToken);
        }
        catch (HttpRequestException)
        {
            // A status the retry loop re-threw; `answered` holds it.
        }
        // The retry loop re-throws every cancellation, and a client timeout reaches it as one. Only
        // the caller's own token means the run was withdrawn and must travel; the rest is the remote
        // falling silent.
        catch (OperationCanceledException ex) when (CallerCancellation.IsTimeout(ex, cancellationToken))
        {
            return UnansweredResult(transportFailure);
        }

        // Every type reads the same host with the same header, so the refusal ends the run.
        if (RefusedResult() is { } refused)
            return refused;

        if (answered is null && transportFailure is not null)
            return UnansweredResult(transportFailure);

        _glucoseRefused = answered == HttpStatusCode.Forbidden;

        if (answered != HttpStatusCode.Unauthorized)
            return null;

        _logger.LogError(
            "[{ConnectorSource}] The remote Nocturne instance at {Url} rejected the connector's credential",
            ConnectorSource,
            _resolvedBaseUrl);
        TrackFailedAuthentication(ConnectorSyncReason.SignInSecretRefused);
        return AuthenticationFailedResult();
    }

    /// <summary>
    ///     The result of a run whose remote accepted the connection and then said nothing. Carries
    ///     the same two fields as
    ///     <see cref="BaseConnectorService{TConfig}.AuthenticationFailedResult"/> and for the same
    ///     reasons, but must not borrow its wording: the credential is not what failed.
    /// </summary>
    private SyncResult UnansweredResult(string? detail = null)
    {
        var unanswered = $"The remote Nocturne instance at {_resolvedBaseUrl} did not answer" +
                         (detail is null ? string.Empty : $": {detail}");

        _logger.LogError("[{ConnectorSource}] {Detail}", ConnectorSource, unanswered);

        return new SyncResult
        {
            Success = false,
            Reason = ConnectorSyncReason.SourceUnreachable,
            Message = unanswered,
            Errors = { unanswered },
        };
    }

    private static readonly HashSet<SyncDataType> PerTypeTreatments =
    [
        SyncDataType.ManualBG, SyncDataType.Boluses, SyncDataType.CarbIntake,
        SyncDataType.BolusCalculations, SyncDataType.Notes, SyncDataType.DeviceEvents,
        SyncDataType.TempBasals, SyncDataType.BasalInjections,
    ];

    /// <summary>
    ///     The types that resume from a stored watermark, with the point each reads: its own
    ///     (<see cref="PerTypeTreatments"/>) or its family's. <see cref="ResumesFrom"/> and the crawl
    ///     read this table, so a type belongs to it only if its crawl starts at that point.
    /// </summary>
    internal static IReadOnlyDictionary<SyncDataType, ResumeKey> WatermarkResumed { get; } =
        PerTypeTreatments
            .ToDictionary(type => type, type => ResumeKey.Of(type))
            .Concat(new Dictionary<SyncDataType, ResumeKey>
            {
                [SyncDataType.Glucose] = ResumeFamily.Glucose,
                [SyncDataType.StateSpans] = ResumeFamily.StateSpans,
                [SyncDataType.DeviceStatus] = ResumeFamily.DeviceStatus,
                [SyncDataType.Activity] = ResumeFamily.Activity,
            })
            .ToDictionary();

    /// <summary>
    ///     The types with no watermark this connector can read, which resume from the crawl state of
    ///     their own collection.
    /// </summary>
    internal static IReadOnlySet<SyncDataType> CrawlStateResumed { get; } = new HashSet<SyncDataType>
    {
        SyncDataType.HeartRate, SyncDataType.Sleep,
    };

    /// <summary>The types the remote serves whole on every run, so they resume from nothing.</summary>
    internal static IReadOnlySet<SyncDataType> ReadWhole { get; } = new HashSet<SyncDataType>
    {
        SyncDataType.Profiles, SyncDataType.Food, SyncDataType.PatientInsulins, SyncDataType.PatientDevices,
    };

    /// <summary>
    ///     Each active type's point, a treatment type's its own. A range reads them too: what it leaves out
    ///     above one is recorded as owed.
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(
        SyncRequest request, NocturneRemoteConnectorConfiguration config) =>
        TypesPointed(ResolveActiveTypes(request, config), config)
            .Where(WatermarkResumed.ContainsKey).Select(type => WatermarkResumed[type]);

    /// <summary>The active types, and activity when the run leaves it out but moves its point (<see cref="LeavesActivityOut"/>).</summary>
    private IEnumerable<SyncDataType> TypesPointed(
        HashSet<SyncDataType> activeTypes, NocturneRemoteConnectorConfiguration config) =>
        LeavesActivityOut(activeTypes, config) ? activeTypes.Append(SyncDataType.Activity) : activeTypes;

    /// <summary>
    ///     The other types that move the activity point, which reads the heart rates and the spans of its categories
    ///     whichever crawl stored them.
    /// </summary>
    private static readonly SyncDataType[] MovesActivityPoint = [SyncDataType.HeartRate, SyncDataType.StateSpans];

    /// <summary>Whether the run moves the activity point and does not crawl activity though it is switched on.</summary>
    private bool LeavesActivityOut(HashSet<SyncDataType> activeTypes, NocturneRemoteConnectorConfiguration config) =>
        activeTypes.Overlaps(MovesActivityPoint)
        && !activeTypes.Contains(SyncDataType.Activity)
        && EnabledTypes(config).Contains(SyncDataType.Activity);

    protected override async Task<SyncResult> PerformSyncInternalAsync(
        SyncRequest request,
        NocturneRemoteConnectorConfiguration config,
        CancellationToken cancellationToken)
    {
        // The credential check answers with its own result, which EnsureAuthenticatedAsync cannot
        // carry, so it runs here, where both entry points converge.
        if (await AuthenticateWithConfigAsync(config, cancellationToken) is { } refused)
            return refused;

        await SignedInAsync(config, cancellationToken);
        _lookups.Prune(LookupSource, Clock.GetUtcNow().UtcDateTime);

        var result = new SyncResult { Success = true };

        var activeTypes = ResolveActiveTypes(request, config);
        var crawledTypes = new List<CrawledType>();

        var access = new ReadAccess();
        IReadOnlySet<SyncDataType> held = new HashSet<SyncDataType>();
        var (devicesCopied, insulinsCopied) = (false, false);
        await UseKnownDevicesAsync(activeTypes, cancellationToken);

        async Task CopyDevicesOnceAsync()
        {
            if (devicesCopied)
                return;

            _links = _links with { Devices = await CopyDevicesAsync(activeTypes, access, config, result, cancellationToken) };
            devicesCopied = true;
        }

        async Task CopyPatientRecordOnceAsync()
        {
            if (!insulinsCopied)
            {
                (var insulins, held) = await CopyInsulinsAsync(activeTypes, access, config, result, cancellationToken);
                _links = _links with { Insulins = insulins };
                insulinsCopied = true;
            }

            await CopyDevicesOnceAsync();
        }

        // Glucose resolves its bound through GlucoseFromAsync, and every other type through
        // ResumeFrom from the request and its own resume point, because each is fetched from its
        // own endpoint. An explicit range (request.To set, as a cursor reset sends) is read as asked.
        Task<DateTime?> ResumeBoundAsync(SyncDataType type)
        {
            if (WatermarkResumed.TryGetValue(type, out var point))
                return ResumeFromAsync(request, () => ResumePointAsync(
                    type.ToString(),
                    point.TreatmentType is { } treatment ? request.Resume.Point(treatment) : request.Resume.Point(point.Family),
                    cancellationToken, request.Resume.IsEstimate(ResumeKey.Of(type))));

            return CrawlStateBoundAsync(type.ToString());
        }

        // A range moves no reach mark, so it leaves no gap above one and has no point to read.
        Task<DateTime?> CrawlStateBoundAsync(string collection) => request.To is null
            ? ResumeFromAsync(request, () => ResumePointAsync(collection, null, cancellationToken))
            : Task.FromResult(request.From);

        async Task CrawlV4Async<T>(
            SyncDataType type, string endpoint, DateTime? from)
            where T : class, IV4Record
        {
            var crawled = await CrawlAsync(type, from, request.To,
                (pageFrom, pageTo) => FetchPagesAsync<T>(endpoint, pageFrom, pageTo, config, cancellationToken),
                r => r.Timestamp,
                async page =>
                {
                    if (page.Any(NamesANewDevice))
                        await CopyDevicesOnceAsync();

                    var records = ImportHelper.PrepareForImport(await WithoutReplacementsAsync(
                        endpoint, page, page.Select(record => record.Id.ToString()).ToHashSet(StringComparer.Ordinal), config,
                        cancellationToken), _links);
                    var edited = await LeftWholeAsync(records, cancellationToken);
                    records.RemoveAll(record => edited.Contains(record.LegacyId!));
                    return records.Count == 0 || await PublishByRouteAsync(records, config, cancellationToken);
                },
                config, result, cancellationToken);
            Crawled(type, from, crawled);
        }

        void Crawled(SyncDataType type, DateTime? from, PagedCrawlOutcome outcome)
        {
            if (outcome.Success)
                crawledTypes.Add(new CrawledType(type, IsFirst: from is null && request.To is null));
        }

        async Task CrawlTempBasalsAsync(DateTime? from) =>
            Crawled(SyncDataType.TempBasals, from, await SyncTempBasalsAsync(from, request.To, config, result, cancellationToken));

        async Task CrawlTypeAsync(SyncDataType type, Func<DateTime?, Task<PagedCrawlOutcome>> crawl)
        {
            var from = await ResumeBoundAsync(type);
            Crawled(type, from, await crawl(from));
        }

        // Until its crawl has succeeded, a run that syncs activity or leaves it out owes it.
        var owesActivity = activeTypes.Contains(SyncDataType.Activity) || LeavesActivityOut(activeTypes, config);

        // Steps, and heart rates whose own type is off, move the activity point, so they come after the activity they were read as a part of.
        async Task CrawlActivityAsync(DateTime? from)
        {
            var readElsewhere = new HashSet<ActivityDestination>();
            if (activeTypes.Contains(SyncDataType.HeartRate))
                readElsewhere.Add(ActivityDestination.HeartRate);
            else if (await ServesAsync(SyncDataType.HeartRate, NocturneRemoteConstants.HeartRateOfEverySource))
                readElsewhere.Add(ActivityDestination.HeartRate);
            if (activeTypes.Contains(SyncDataType.Sleep))
                readElsewhere.Add(ActivityDestination.SleepSession);
            if (await ServesAsync(SyncDataType.Steps, NocturneRemoteConstants.StepsOfEverySource))
                readElsewhere.Add(ActivityDestination.StepCount);

            var crawled = await SyncActivityAsync(from, request.To, config, result, readElsewhere, cancellationToken);
            owesActivity = !crawled.Success;
            var landed = crawled.Success;
            if (!owesActivity && readElsewhere.Contains(ActivityDestination.StepCount))
                landed &= (await SyncEverySourceAsync<StepCount>(
                    SyncDataType.Activity, NocturneRemoteConstants.StepsOfEverySource, EveryStepCollection, step => step.Timestamp,
                    ImportHelper.PrepareSeriesForImport,
                    await CrawlStateBoundAsync(EveryStepCollection), request.To, config, result, cancellationToken)).Success;
            if (!owesActivity && readElsewhere.Contains(ActivityDestination.HeartRate) && !activeTypes.Contains(SyncDataType.HeartRate))
                landed &= (await CrawlEveryHeartRateAsync(
                    SyncDataType.Activity, await CrawlStateBoundAsync(EveryHeartRateCollection))).Success;
            Crawled(SyncDataType.Activity, from, crawled with { Success = landed });
        }

        // A type the token may not read is no part of the activity list either.
        async Task<bool> ServesAsync(SyncDataType type, string everySource)
        {
            try
            {
                var serves = await ServesEverySourceAsync(everySource, config, cancellationToken);
                access.Read.Add(type);
                return serves;
            }
            catch (TokenLacksRightException ex)
            {
                access.Refuse(type, ex, _logger);
                return false;
            }
        }

        Task<PagedCrawlOutcome> CrawlEveryHeartRateAsync(SyncDataType countedAs, DateTime? from) =>
            SyncEverySourceAsync<HeartRate>(
                countedAs, NocturneRemoteConstants.HeartRateOfEverySource, EveryHeartRateCollection,
                heartRate => heartRate.Timestamp, ImportHelper.PrepareSeriesForImport,
                from, request.To, config, result, cancellationToken);

        async Task CrawlFoodAsync()
        {
            await SyncFoodAsync(config, result, activeTypes, cancellationToken);
            crawledTypes.Add(new CrawledType(SyncDataType.Food, IsFirst: false));
        }

        async Task CrawlHeartRateAsync()
        {
            var ofEverySource = await ServesEverySourceAsync(NocturneRemoteConstants.HeartRateOfEverySource, config, cancellationToken);
            var from = ofEverySource
                ? await CrawlStateBoundAsync(EveryHeartRateCollection)
                : await ResumeBoundAsync(SyncDataType.HeartRate);
            Crawled(SyncDataType.HeartRate, from, ofEverySource
                ? await CrawlEveryHeartRateAsync(SyncDataType.HeartRate, from)
                : await SyncHeartRateAsync(from, request.To, config, result, cancellationToken));
        }

        // After activity, or a run that ends between them would move the activity point past what it did not read.
        foreach (var type in activeTypes.Except(PatientRecordTypes).OrderBy(MovesActivityPoint.Contains))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // A new reading does not wait for the insulins and devices of the remote.
            if (type != SyncDataType.Glucose)
                await CopyPatientRecordOnceAsync();
            if (held.Contains(type))
                continue;

            try
            {
                if (MovesActivityPoint.Contains(type) && owesActivity)
                    await OweUnreadAsync(
                        request, nameof(SyncDataType.Activity), request.Resume.Point(ResumeFamily.Activity), cancellationToken);

                await (type switch
                {
                    SyncDataType.Glucose => CrawlV4Async<SensorGlucose>(type, NocturneRemoteConstants.SensorGlucose, await GlucoseFromAsync(request, type.ToString(), cancellationToken)),
                    SyncDataType.ManualBG => CrawlV4Async<BGCheck>(type, NocturneRemoteConstants.BGChecks, await ResumeBoundAsync(type)),
                    SyncDataType.Boluses => CrawlV4Async<Bolus>(type, NocturneRemoteConstants.Boluses, await ResumeBoundAsync(type)),
                    SyncDataType.TempBasals => CrawlTempBasalsAsync(await ResumeBoundAsync(type)),
                    SyncDataType.BasalInjections => CrawlV4Async<BasalInjection>(type, NocturneRemoteConstants.BasalInjections, await ResumeBoundAsync(type)),
                    SyncDataType.CarbIntake => CrawlV4Async<CarbIntake>(type, NocturneRemoteConstants.CarbIntake, await ResumeBoundAsync(type)),
                    SyncDataType.BolusCalculations => CrawlV4Async<BolusCalculation>(type, NocturneRemoteConstants.BolusCalculations, await ResumeBoundAsync(type)),
                    SyncDataType.Notes => CrawlV4Async<Note>(type, NocturneRemoteConstants.Notes, await ResumeBoundAsync(type)),
                    SyncDataType.DeviceEvents => CrawlV4Async<DeviceEvent>(type, NocturneRemoteConstants.DeviceEvents, await ResumeBoundAsync(type)),
                    SyncDataType.StateSpans => CrawlTypeAsync(type, async from => await SyncStateSpansAsync(
                        from, await CrawlStateBoundAsync(ActivationCollection), request.To, config, result, activeTypes, cancellationToken)),
                    SyncDataType.Profiles => SyncProfilesAsync(config, result, activeTypes, cancellationToken),
                    SyncDataType.DeviceStatus => CrawlTypeAsync(type, from => SyncDeviceStatusAsync(from, request.To, config, result, cancellationToken)),
                    SyncDataType.Activity => CrawlActivityAsync(await ResumeBoundAsync(type)),
                    SyncDataType.HeartRate => CrawlHeartRateAsync(),
                    SyncDataType.Sleep => CrawlTypeAsync(type, from => SyncSleepAsync(from, request.To, config, result, cancellationToken)),
                    SyncDataType.Food => CrawlFoodAsync(),
                    _ => throw new NotSupportedException($"{ServiceName} has no sync for {type}.")
                });
                access.Read.Add(type);
            }
            catch (TokenLacksRightException ex)
            {
                access.Refuse(type, ex, _logger);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, type, ex);
            }
        }

        await CopyPatientRecordOnceAsync();

        try
        {
            await CompareAsync(crawledTypes, activeTypes, request, config, result, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            RecordStepSyncError(result, "comparison", ex);
        }

        result.TypesNotPermitted.AddRange(access.Refused);
        await RememberTypesNotPermittedAsync(access, config, cancellationToken);
        return result;
    }

    /// <summary>
    ///     Crawls one type through <see cref="BaseConnectorService{TConfig}.CrawlAndPublishAsync{T}"/>,
    ///     keyed by the type, and records its count.
    /// </summary>
    private async Task<PagedCrawlOutcome> CrawlAsync<T>(
        SyncDataType type, DateTime? from, DateTime? to,
        Func<DateTime?, DateTime?, IAsyncEnumerable<T[]>> pages,
        Func<T, DateTime?> timeOf,
        Func<List<T>, Task<bool>> publish,
        NocturneRemoteConnectorConfiguration config,
        SyncResult result,
        CancellationToken cancellationToken,
        int? pageSize = null,
        string? collection = null)
    {
        var outcome = await CrawlAndPublishAsync(
            collection ?? type.ToString(), from, to, pages, timeOf, page => publish(page.ToList()),
            pageSize ?? config.MaxCount, cancellationToken);

        RecordPublishOutcome(result, type, outcome);
        return outcome;
    }

    /// <remarks>
    ///     A temp basal publish deletes the stored spans its batch lacks, from the batch's first start to its
    ///     last, so each batch must hold every span the remote has there. A page cuts the list anywhere among the
    ///     spans of one start: what the page before it held is still at the remote, and the spans at the oldest
    ///     start of a full page are written by a publish that deletes none, since the next page can hold more. They
    ///     are published again as a complete read once a page starts below them or the pages end, which shows that
    ///     no more of them are to come. A crawl that stops earlier leaves them to the one that resumes there.
    /// </remarks>
    private Task<PagedCrawlOutcome> SyncTempBasalsAsync(
        DateTime? from, DateTime? to, NocturneRemoteConnectorConfiguration config, SyncResult result,
        CancellationToken ct)
    {
        IReadOnlySet<string> pageBefore = new HashSet<string>();
        List<TempBasal> unjudged = [];
        return CrawlAsync(SyncDataType.TempBasals, from, to,
            PagesAsync,
            span => span.StartTimestamp,
            page => PublishByRouteAsync(
                ImportHelper.PrepareForImport(page, _links), config, ct, publish: Recorrecting ? null : PublishPageAsync),
            config, result, ct);

        async IAsyncEnumerable<TempBasal[]> PagesAsync(DateTime? pageFrom, DateTime? pageTo)
        {
            unjudged = [];
            await foreach (var page in FetchPagesAsync<TempBasal>(NocturneRemoteConstants.TempBasals, pageFrom, pageTo, config, ct))
                yield return page;

            if (unjudged.Count > 0 && !await PublishByRouteAsync(unjudged, config, ct, publish: JudgeAsync))
                throw new InvalidOperationException("The store refused the oldest temp basals of the crawl.");
        }

        Task<bool> JudgeAsync(
            IConnectorPublisher publisher, IEnumerable<TempBasal> spans, string source, WriteOrigin origin,
            CancellationToken token) =>
            PublishUneditedAsync(publisher, spans.ToList(), source, origin, reconcile: true, token);

        // One a person edited is not written, and is still at the remote.
        async Task<bool> PublishUneditedAsync(
            IConnectorPublisher publisher, List<TempBasal> spans, string source, WriteOrigin origin, bool reconcile,
            CancellationToken token)
        {
            var edited = await LeftWholeAsync(spans, token);
            var unedited = spans.Where(span => !edited.Contains(span.LegacyId!)).ToList();
            return unedited.Count == 0 || await publisher.Treatments.PublishTempBasalsAsync(
                unedited, source, origin, token, kept: edited.Count == 0 ? pageBefore : pageBefore.Union(edited).ToHashSet(),
                reconcile: reconcile);
        }

        async Task<bool> PublishPageAsync(
            IConnectorPublisher publisher, IEnumerable<TempBasal> page, string source, WriteOrigin origin,
            CancellationToken token)
        {
            var spans = page.ToList();
            if (unjudged.Count > 0 && spans.Max(Start) < Start(unjudged[0])
                && !await JudgeAsync(publisher, unjudged, source, origin, token))
                return false;

            var oldest = spans.Min(Start);
            var full = spans.Count >= config.MaxCount;
            var whole = spans.Where(span => !full || Start(span) > oldest).ToList();
            var cut = spans.Where(span => full && Start(span) == oldest).ToList();

            var landed = await PublishUneditedAsync(publisher, whole, source, origin, reconcile: true, token)
                && await PublishUneditedAsync(publisher, cut, source, origin, reconcile: false, token);

            var ids = spans.Select(span => span.LegacyId!).ToHashSet();
            if (whole.Count == 0)
                ids.UnionWith(pageBefore);
            pageBefore = ids;
            unjudged = cut;
            return landed;
        }

        static DateTime Start(TempBasal span) => RecordTime.AtMillisecond(span.StartTimestamp);
    }

    /// <summary><see cref="ICopiedRecords.GetLeftWholeAsync{T}"/>, for the types <see cref="IPartlyMarkedEdits"/> says to read so.</summary>
    private async Task<IReadOnlySet<string>> LeftWholeAsync<T>(IReadOnlyCollection<T> records, CancellationToken ct)
        where T : class, IV4Record =>
        typeof(IPartlyMarkedEdits).IsAssignableFrom(typeof(T)) && typeof(T) != typeof(SensorGlucose) && records.Count > 0 && Publisher is { IsAvailable: true } publisher
            ? await publisher.Copied.GetLeftWholeAsync<T>([.. records.Select(record => record.LegacyId!)], ConnectorSource, ct)
            : new HashSet<string>();

    private const string ActivationCollection = "ProfileActivations";

    /// <summary>How many profile activations are stored between two looks at the time a run has left: each is settled on its own.</summary>
    private const int ActivationPageSize = 500;

    /// <param name="activationsFrom">
    ///     Where the crawls of the activations stand, or null until they have reached any. They keep a crawl state of
    ///     their own: a mirror can hold switches and no span, and a history too long for one run goes on in the next.
    /// </param>
    private async Task<PagedCrawlOutcome> SyncStateSpansAsync(
        DateTime? from, DateTime? activationsFrom, DateTime? to, NocturneRemoteConnectorConfiguration config, SyncResult result,
        HashSet<SyncDataType> activeTypes, CancellationToken ct)
    {
        var spans = await CrawlAsync(SyncDataType.StateSpans, from, to,
            (pageFrom, pageTo) => FetchPagesAsync<StateSpan>(NocturneRemoteConstants.StateSpans, pageFrom, pageTo, config, ct),
            s => s.StartTimestamp,
            async page => await PublishByRouteAsync(
                await WithoutReopenedAsync(ImportHelper.PrepareStateSpansForImport(page), ct), config, ct),
            config, result, ct);

        await CrawlAsync(SyncDataType.StateSpans, activationsFrom, to,
            (pageFrom, pageTo) => FetchProfileActivationPagesAsync(pageFrom, pageTo, to, config, ct),
            activation => activation.StartTimestamp,
            page => PublishByRouteAsync(page, config, ct),
            config, result, ct, ActivationPageSize, ActivationCollection);

        if (from is not null && to is null && !_glucoseRefused)
            await foreach (var missed in FetchMissedExclusionEndsAsync(config, ct))
                await PublishRecordTypeAsync(result, activeTypes, missed, config, ct, "data exclusions that ended");
        return spans;
    }

    /// <summary>
    ///     The remote's ended data exclusions that this instance holds open, or does not hold because the store
    ///     refuses one with no end.
    /// </summary>
    /// <remarks>
    ///     The remote lists spans by overlap, so an exclusion it ended before the point a crawl resumes from is in no
    ///     later crawl. A copy refused while it was open left nothing here to ask for by id, so the ended exclusions
    ///     are read whole, a page for each <see cref="NocturneRemoteConnectorConfiguration.MaxCount"/> of them. The read needs
    ///     glucose access, so it is not made with a token the remote refused glucose to. An exclusion the remote does
    ///     not list as ended is left as it is stored: the remote may have deleted it. This read leaves
    ///     one a person ended, moved to another category or deleted here as they left it. The crawl writes any span it
    ///     lists whole, so an end the remote gives inside the crawl's range replaces a person's.
    /// </remarks>
    private async IAsyncEnumerable<List<StateSpan>> FetchMissedExclusionEndsAsync(
        NocturneRemoteConnectorConfiguration config, [EnumeratorCancellation] CancellationToken ct)
    {
        if (Publisher is not { IsAvailable: true } publisher)
            yield break;

        IReadOnlyDictionary<string, DateTime>? open = null;
        await foreach (var page in FetchPagesAsync<StateSpan>(NocturneRemoteConstants.EndedDataExclusions, null, null, config, ct))
        {
            var ended = ImportHelper.PrepareStateSpansForImport(page
                .Where(span => span is { Category: StateSpanCategory.DataExclusion, EndTimestamp: not null })
                .Where(span => (span.OriginalId ?? span.Id) is { Length: > 0 }));
            if (ended.Count == 0)
                continue;

            open ??= await publisher.Metadata.GetOpenStateSpansAsync(ConnectorSource, StateSpanCategory.DataExclusion, ct);
            var taken = await publisher.Metadata.GetTakenStateSpanKeysAsync([.. ended.Select(span => span.OriginalId!)], ct);
            List<StateSpan> missed = [.. ended.Where(span => open.ContainsKey(span.OriginalId!) || !taken.Contains(span.OriginalId!))];
            if (missed.Count > 0)
                yield return missed;
        }
    }

    /// <summary>
    ///     <paramref name="page"/> less each span with no end whose original id names a stored live span with the
    ///     same start and an end, whatever category a person moved it to. The store writes a span again with the end
    ///     it is sent, so the remote's open copy of an exercise this instance has ended would reopen it. Ids and
    ///     starts are compared as the store keeps them: an id in its stored case
    ///     (<see cref="LegacyIdCase.Stored"/>) and a start at the millisecond (<see cref="RecordTime.AtMillisecond"/>).
    ///     A key <see cref="ImportHelper.PrepareStateSpansForImport"/> gives carries the connector's prefix and is never
    ///     uuid-shaped, so the case rule changes only an id that reaches here unprefixed.
    /// </summary>
    private async Task<List<StateSpan>> WithoutReopenedAsync(List<StateSpan> page, CancellationToken ct)
    {
        var open = page.Where(span => span is { EndTimestamp: null, OriginalId: not null }).ToList();
        if (open.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return page;

        var stored = await publisher.Metadata.GetStateSpansKeyedAsync([.. open.Select(span => span.OriginalId!)], ct);
        var ended = stored.Where(span => span.EndTimestamp is not null).Select(AsStored).ToHashSet();

        return [.. page.Where(span => span.EndTimestamp is not null || !ended.Contains(AsStored(span)))];

        static (string?, DateTime) AsStored(StateSpan span) =>
            (LegacyIdCase.Stored(span.OriginalId), RecordTime.AtMillisecond(span.StartTimestamp));
    }

    /// <summary>
    ///     The activations in force on the remote from <paramref name="from"/> to <paramref name="until"/> that started by
    ///     <paramref name="startedBy"/>, newest first.
    /// </summary>
    /// <remarks>
    ///     A switch can apply long after it started, once what ran over it is over. So a crawl that goes on below what it
    ///     copied asks for the whole time again, and not only for the time before its mark. A remote can answer with only the
    ///     newest of a long history and does not say so, so it is asked again below the oldest it gave until it gives none
    ///     that is older.
    /// </remarks>
    private async IAsyncEnumerable<ProfileActivation[]> FetchProfileActivationPagesAsync(
        DateTime? from, DateTime? startedBy, DateTime? until, NocturneRemoteConnectorConfiguration config,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var bound = until;
        // A page is filled before it is given: one with only the switch at the mark would move a crawl no further.
        ProfileActivation[] unsent = [];
        // One that gave activations before has them: a 404 of a proxy must not end a history that is still owed.
        var hasActivations = await HasReachMarkAsync(ActivationCollection, ct);
        while (await FetchAppliedProfileActivationsAsync(from, bound, config, ct, hasActivations) is { Count: > 0 } served)
        {
            hasActivations = true;
            var older = served.Select(ToProfileActivation)
                .Where(activation => bound is null || activation.StartTimestamp < bound)
                .OrderByDescending(activation => activation.StartTimestamp)
                .ToList();
            if (older.Count == 0)
                break;

            foreach (var page in unsent.Concat(older.Where(activation => !(activation.StartTimestamp > startedBy))).ToList().Chunk(ActivationPageSize))
            {
                unsent = page;
                if (page.Length < ActivationPageSize)
                    break;
                yield return page;
                unsent = [];
            }

            bound = older[^1].StartTimestamp;
            if (bound <= (from ?? DateTime.UnixEpoch))
                break;
        }

        if (unsent.Length > 0)
            yield return unsent;
    }

    /// <summary>
    ///     The activations in force on the remote during the window, from its first one when <paramref name="from"/> is
    ///     null, or null from a remote that predates them, whose profile switches arrive as the Profile spans
    ///     <see cref="SyncStateSpansAsync"/> already replayed.
    /// </summary>
    private async Task<List<ProfileActivationDto>?> FetchAppliedProfileActivationsAsync(
        DateTime? from, DateTime? to, NocturneRemoteConnectorConfiguration config, CancellationToken ct, bool hasActivations = false)
    {
        // Left out, the remote reads it as a month before the end.
        var url = $"{NocturneRemoteConstants.ProfileActivations}?applied=true&from={(from ?? DateTime.UnixEpoch).ToUniversalTime():o}";
        if (to.HasValue)
            url += $"&to={to.Value.ToUniversalTime():o}";

        try
        {
            using var response = await GetWithHeadersAsync(BuildAbsoluteUrl(url), _authHeaders, ct);
            if (response.StatusCode == HttpStatusCode.NotFound && !hasActivations)
                return null;
            if (response.IsSuccessStatusCode
                && await DeserializeResponseAsync<List<ProfileActivationDto>>(response, ct) is { } activations)
                return activations;
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            _logger.LogDebug(ex, "[{ConnectorSource}] Retrying the profile activation fetch", ConnectorSource);
        }

        return await FetchOrFailAsync<List<ProfileActivationDto>>(
            url, NocturneRemoteConstants.ProfileActivations, config, ct);
    }

    /// <summary>
    ///     A remote activation as this instance stores it: keyed by the remote's id, with the end the
    ///     remote settled it with, a temporary one's length, and what its uploader said of it.
    /// </summary>
    private static ProfileActivation ToProfileActivation(ProfileActivationDto remote)
    {
        var said = KeptField.Add(null, ProfileActivation.NotesKey, remote.Notes);
        return new ProfileActivation
        {
            StartTimestamp = remote.StartMills.ToUtcDateTime(),
            EndTimestamp = remote.EndMills is { } end ? end.ToUtcDateTime() : null,
            RequestedDurationMs = remote.IsTemporary && remote.EndMills is { } temporaryEnd
                ? temporaryEnd - remote.StartMills
                : null,
            BaseProfileName = remote.BaseProfileName,
            Percentage = remote.Percentage,
            TimeshiftMs = (long)Math.Round(remote.TimeshiftHours * 3_600_000),
            App = remote.App,
            EnteredBy = remote.EnteredBy,
            SyncIdentifier = remote.Id.ToString(),
            AdditionalProperties = remote.IsAnnouncement ? UploadedRest.KeepAnnouncement(said) : said,
        };
    }

    private async Task SyncProfilesAsync(
        NocturneRemoteConnectorConfiguration config, SyncResult result,
        HashSet<SyncDataType> activeTypes, CancellationToken ct)
    {
        var served = false;
        await foreach (var page in FetchPagesAsync<Profile>(NocturneRemoteConstants.ProfileRecords, null, null, config, ct))
        {
            served = true;
            await PublishRecordTypeAsync(result, activeTypes, page.ToList(), config, ct);
        }

        if (!served)
            await PublishRecordTypeAsync<Profile>(result, activeTypes, [], config, ct);
    }

    /// <remarks>
    ///     DeviceStatus uses the v1 API because the publisher only supports the legacy model. The
    ///     remote instance exposes v1 compatibility endpoints.
    /// </remarks>
    private Task<PagedCrawlOutcome> SyncDeviceStatusAsync(
        DateTime? from, DateTime? to, NocturneRemoteConnectorConfiguration config, SyncResult result,
        CancellationToken ct) =>
        CrawlAsync(SyncDataType.DeviceStatus, from, to,
            (pageFrom, pageTo) => FetchV1DeviceStatusPagesAsync(pageFrom, pageTo, config, ct),
            DeviceStatusTime,
            page => PublishByRouteAsync(page, config, ct),
            config, result, ct);

    /// <remarks>
    ///     A remote that predates the activity window ignores its bounds and answers newest first from
    ///     its whole history. When the floor of the range lies within its newest
    ///     <see cref="V4ApiLimits.MaxMergedPageWindow"/> records, the range is read in full. A capped
    ///     remote serves nothing past those, so a deeper range fails and records only what it read.
    /// </remarks>
    /// <param name="readElsewhere">
    ///     What the run reads from an endpoint of its own. The remote's activity list carries it as activities too, and it is
    ///     left out here, so each kind has one writer.
    /// </param>
    private async Task<PagedCrawlOutcome> SyncActivityAsync(
        DateTime? from, DateTime? to, NocturneRemoteConnectorConfiguration config, SyncResult result,
        IReadOnlySet<ActivityDestination> readElsewhere, CancellationToken ct)
    {
        var leftOut = 0;
        var outcome = await CrawlAsync(SyncDataType.Activity, from, to,
            (pageFrom, pageTo) => FetchPagesAsync<Activity>(NocturneRemoteConstants.Activity, pageFrom, pageTo, config, ct, ActivityTime),
            ActivityTime,
            async page =>
            {
                var kept = page.Where(activity => !readElsewhere.Contains(ActivityRouting.Classify(activity))).ToList();
                if (!await PublishByRouteAsync(ImportHelper.PrepareActivitiesForImport(kept), config, ct))
                    return false;

                // Only a page the crawl counted holds records to take off the count again.
                leftOut += page.Count - kept.Count;
                return true;
            },
            config, result, ct);

        result.ItemsSynced[SyncDataType.Activity] -= leftOut;
        return outcome;
    }

    private const string EveryHeartRateCollection = "HeartRateOfEverySource";
    private const string EveryStepCollection = "StepsOfEverySource";

    /// <summary>
    ///     Whether the remote lists the records of every source at <paramref name="endpoint"/>. One before that endpoint
    ///     looks for a record by that name and does not find it.
    /// </summary>
    private async Task<bool> ServesEverySourceAsync(
        string endpoint, NocturneRemoteConnectorConfiguration config, CancellationToken ct)
    {
        JsonElement[] missing = [];
        var at = DateTime.UnixEpoch;
        var served = await FetchOrFailAsync(
            $"{endpoint}?from={at:o}&to={at:o}&count=1", endpoint, config, ct, whenNotFound: missing);
        return !ReferenceEquals(served, missing);
    }

    /// <summary>
    ///     Copies the heart rates or step counts of every source the remote has, each with that source as its origin,
    ///     so the day rule and the choice of this instance apply to them.
    /// </summary>
    /// <remarks>
    ///     The crawl state is kept apart from that of the list of one source a day, so the first run that finds the
    ///     endpoint reads the whole history and gives the records already stored their origin.
    /// </remarks>
    private Task<PagedCrawlOutcome> SyncEverySourceAsync<T>(
        SyncDataType type, string endpoint, string collection, Func<T, DateTime> timeOf, Func<T, T> prepare,
        DateTime? from, DateTime? to,
        NocturneRemoteConnectorConfiguration config, SyncResult result, CancellationToken ct)
        where T : ProcessableDocumentBase =>
        CrawlAsync(type, from, to,
            (pageFrom, pageTo) => FetchSeriesPagesAsync(endpoint, timeOf, pageFrom, pageTo, config, ct),
            record => timeOf(record),
            page => PublishByRouteAsync(page.Select(prepare).ToList(), config, ct),
            config, result, ct, collection: collection);

    /// <remarks>
    ///     For a remote that lists one source a day and does not say which others it has. A type with no watermark this
    ///     connector can read resumes from the crawl state of its own collection.
    /// </remarks>
    private Task<PagedCrawlOutcome> SyncHeartRateAsync(
        DateTime? from, DateTime? to, NocturneRemoteConnectorConfiguration config, SyncResult result,
        CancellationToken ct) =>
        CrawlAsync(SyncDataType.HeartRate, from, to,
            (pageFrom, pageTo) => FetchSeriesPagesAsync<HeartRate>(
                NocturneRemoteConstants.HeartRate, heartRate => heartRate.Timestamp, pageFrom, pageTo, config, ct),
            heartRate => heartRate.Timestamp,
            page => PublishByRouteAsync(page, config, ct),
            config, result, ct);

    /// <remarks>
    ///     Resumes as described on <see cref="SyncHeartRateAsync"/>. The list omits each session's stages and
    ///     biometric samples, which only the read by id returns, so a page of
    ///     <see cref="SleepPageSize"/> sessions costs that many requests on top of the list request,
    ///     and publishes before the next page is read.
    /// </remarks>
    private Task<PagedCrawlOutcome> SyncSleepAsync(
        DateTime? from, DateTime? to, NocturneRemoteConnectorConfiguration config, SyncResult result,
        CancellationToken ct) =>
        CrawlAsync(SyncDataType.Sleep, from, to,
            (pageFrom, pageTo) => FetchSleepSessionPagesAsync(pageFrom, pageTo, config, ct),
            session => session.StartTime,
            page => PublishByRouteAsync(ImportHelper.PrepareSleepForImport(page), config, ct),
            config, result, ct, SleepPageSize);

    private const int SleepPageSize = 25;

    private async IAsyncEnumerable<SleepSession[]> FetchSleepSessionPagesAsync(
        DateTime? from, DateTime? to,
        NocturneRemoteConnectorConfiguration config,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var page in FetchPagesAsync<SleepSession>(
                           NocturneRemoteConstants.SleepSessions, from, to, config, ct, limit: SleepPageSize))
        {
            yield return await WithStagesAsync(page, config, ct);
        }
    }

    /// <summary>The <paramref name="listed"/> sessions as the read by id returns them, with their stages and samples.</summary>
    private async Task<SleepSession[]> WithStagesAsync(
        IEnumerable<SleepSession> listed, NocturneRemoteConnectorConfiguration config, CancellationToken ct)
    {
        var sessions = new List<SleepSession>();
        foreach (var session in listed)
            sessions.Add(await FetchOrFailAsync<SleepSession>(
                $"{NocturneRemoteConstants.SleepSessions}/{session.Id}",
                NocturneRemoteConstants.SleepSessions, config, ct));
        return [.. sessions];
    }

    /// <summary>The narrowest window a heart rate read covers.</summary>
    /// <remarks>
    ///     A day of per-minute readings is 1,440 from one source, three pages at the default page
    ///     size, so a window of this span is a few requests and is held in memory whole.
    /// </remarks>
    private static readonly TimeSpan SeriesWindow = TimeSpan.FromDays(1);

    /// <summary>
    ///     Heart rate pages, newest first, from <paramref name="from"/> to <paramref name="to"/>, both
    ///     inclusive. A missing <paramref name="to"/> is now, and a missing <paramref name="from"/> is
    ///     the oldest reading the remote holds.
    /// </summary>
    /// <remarks>
    ///     The remote answers a range oldest first and only when it has both bounds, the lower
    ///     inclusive and the upper exclusive, so the range is read in windows stepping down from the
    ///     top, and each window's readings are published newest first. A window starts at
    ///     <see cref="SeriesWindow"/>, doubles after a window with no reading, so a gap of N days
    ///     costs O(log N) requests, and is narrowed toward <see cref="SeriesWindow"/> while its
    ///     first page is full, so no window holds more than a few pages. A window is never read from above the mark a crawl resumes from, and a window is
    ///     read to its end before any of it is published.
    ///     <para>
    ///     The remote orders only by time, so skipping past a full page could pass over one of several
    ///     readings sharing the time at its end. A window larger than a page is read from the time its
    ///     last page ended, which returns the readings at that time again, and those already held are
    ///     dropped. A single time holding more readings than a page fails the read, since no bound
    ///     moves past it.
    ///     </para>
    /// </remarks>
    private async IAsyncEnumerable<T[]> FetchSeriesPagesAsync<T>(
        string endpoint, Func<T, DateTime> timeOf, DateTime? from, DateTime? to,
        NocturneRemoteConnectorConfiguration config,
        [EnumeratorCancellation] CancellationToken ct)
        where T : ProcessableDocumentBase
    {
        var above = (to ?? Clock.GetUtcNow().UtcDateTime) + TimeSpan.FromMicroseconds(1);

        var lowest = from ?? await OldestAsync(endpoint, timeOf, above, config, ct);
        if (lowest is null)
            yield break;

        var floor = lowest.Value;
        var span = SeriesWindow;
        while (above > floor)
        {
            var below = above - floor > span ? above - span : floor;
            var firstPage = await ReadSeriesRangeAsync<T>(endpoint, below, above, config.MaxCount, config, ct);
            while (firstPage.Count == config.MaxCount && above - below > SeriesWindow)
            {
                var half = (above - below) / 2;
                below = above - (half > SeriesWindow ? half : SeriesWindow);
                firstPage = await ReadSeriesRangeAsync<T>(endpoint, below, above, config.MaxCount, config, ct);
            }

            var window = await ReadSeriesWindowAsync(endpoint, timeOf, below, above, firstPage, config, ct);
            window.Reverse();
            foreach (var page in window.Chunk(config.MaxCount))
                yield return page;

            span = window.Count > 0 ? SeriesWindow : span * 2;
            above = below;
        }
    }

    private async Task<DateTime?> OldestAsync<T>(
        string endpoint, Func<T, DateTime> timeOf, DateTime to, NocturneRemoteConnectorConfiguration config, CancellationToken ct) =>
        await ReadSeriesRangeAsync<T>(endpoint, DateTime.UnixEpoch, to, 1, config, ct) is [var oldest] ? timeOf(oldest) : null;

    private async Task<List<T>> ReadSeriesWindowAsync<T>(
        string endpoint, Func<T, DateTime> timeOf, DateTime from, DateTime to, List<T> firstPage, NocturneRemoteConnectorConfiguration config,
        CancellationToken ct)
        where T : ProcessableDocumentBase
    {
        var window = new List<T>(firstPage);
        var page = firstPage;
        var cursor = from;

        while (page.Count == config.MaxCount)
        {
            var last = timeOf(page[^1]);
            if (last == cursor)
                throw FetchFailed(
                    endpoint,
                    $"more readings share one time than the page size of {config.MaxCount}",
                    ConnectorSyncReason.FetchFailed);

            cursor = last;
            var heldAtCursor = window.Where(r => timeOf(r) == cursor).Select(r => r.Id).ToHashSet();
            page = await ReadSeriesRangeAsync<T>(endpoint, cursor, to, config.MaxCount, config, ct);
            window.AddRange(page.Where(r => timeOf(r) != cursor || !heldAtCursor.Contains(r.Id)));
        }

        return window;
    }

    private async Task<List<T>> ReadSeriesRangeAsync<T>(
        string endpoint, DateTime from, DateTime to, int count, NocturneRemoteConnectorConfiguration config, CancellationToken ct) =>
        [.. await FetchOrFailAsync<T[]>(
            $"{endpoint}?from={from.ToUniversalTime():o}&to={to.ToUniversalTime():o}&count={count}&skip=0",
            endpoint, config, ct)];

    private static DateTime? ActivityTime(Activity activity) =>
        activity.Mills > 0 ? RepresentableInstant.Of(activity.Mills) : null;

    private async Task SyncFoodAsync(
        NocturneRemoteConnectorConfiguration config, SyncResult result,
        HashSet<SyncDataType> activeTypes, CancellationToken ct)
    {
        // Foods endpoint returns a flat array, not PaginatedResponse
        var foods = new List<Food>();
        Food[] page;
        do
        {
            page = await FetchOrFailAsync<Food[]>(
                $"{NocturneRemoteConstants.Foods}?count={config.MaxCount}&skip={foods.Count}",
                NocturneRemoteConstants.Foods, config, ct);
            foods.AddRange(page);
        } while (page.Length == config.MaxCount);

        _remoteFoods = [.. foods.Select(food => food.Id).OfType<string>()];

        // Food carries no per-record time, so no timestamp selector is supplied.
        await PublishRecordTypeAsync(result, activeTypes, foods, config, ct);
    }

    /// <summary>
    ///     One payload from the remote instance, fetched under the tenant's retry budget, raising
    ///     <see cref="BaseConnectorService{TConfig}.FetchFailed"/> rather than answering with nothing.
    /// </summary>
    /// <remarks>
    ///     Mirrors the Nightscout connector's fetch layer so both crawls give up on the same
    ///     condition. A transient status is retried; a status the remote keeps returning and a body
    ///     that will not parse are reported as no payload, which becomes the raised failure here. An
    ///     exhausted budget does not reach that point — the retry loop re-throws the last transient
    ///     exception, which already names the status.
    /// </remarks>
    /// <exception cref="TokenLacksRightException">The token may not read the endpoint (<see cref="ReadScopeOf"/>).</exception>
    private async Task<T> FetchOrFailAsync<T>(
        string relativeUrl,
        string operationName,
        NocturneRemoteConnectorConfiguration config,
        CancellationToken ct,
        T? whenNotFound = null) where T : class
    {
        // Captured rather than logged alone, because the tenant reads the sync card and not the
        // connector logs, and a refused scope is the failure they can actually act on.
        string? refusal = null;
        string? transportFailure = null;
        string? failure = null;
        string? missingScope = null;
        var notFound = false;

        var payload = await ExecuteWithRetryAsync(
            async () =>
            {
                refusal = null;
                transportFailure = null;
                failure = null;
                try
                {
                    var response = await GetWithHeadersAsync(BuildAbsoluteUrl(relativeUrl), _authHeaders, ct);

                    if (response.IsSuccessStatusCode)
                        return await DeserializeResponseAsync<T>(response, ct);

                    refusal = $"HTTP {(int)response.StatusCode} {response.StatusCode}";
                    // A page a proxy answers with while the remote restarts is not the remote's own answer.
                    notFound = response.StatusCode == HttpStatusCode.NotFound
                        && (await response.Content.ReadAsStringAsync(ct)).TrimStart() is "" or ['{', ..];
                    if (response.StatusCode == HttpStatusCode.Forbidden && ReadScopeOf(operationName) is { } scope
                        && IsScopeRefusal(await response.Content.ReadAsStringAsync(ct), scope))
                        missingScope = scope;
                    throw new HttpRequestException(
                        $"{refusal}: {await ReadFailureBodyAsync(response, config, ct)}",
                        null,
                        response.StatusCode);
                }
                catch (Exception ex) when (IsTransportFailure(ex))
                {
                    transportFailure = DescribeTransportFailure(ex);
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // ExecuteWithRetryAsync deliberately converts parse/unexpected failures to a
                    // null payload. Preserve the cause here so a tenant does not have to inspect
                    // connector logs to distinguish malformed responses from an empty page.
                    failure = DescribeFailure(ex);
                    throw;
                }
            },
            maxRetries: config.MaxRetryAttempts,
            operationName: operationName,
            cancellationToken: ct);

        if (payload is null && missingScope is not null)
            throw new TokenLacksRightException(missingScope);
        if (payload is null && notFound && whenNotFound is not null)
            return whenNotFound;

        return payload ?? throw FetchFailed(operationName, refusal ?? transportFailure ?? failure);
    }

    /// <summary>
    ///     Whether a 403 is the remote's own answer to a token without <paramref name="scope"/>: it names the scope, or
    ///     has no body on an older remote. A page a proxy or firewall answers with is neither, and can pass.
    /// </summary>
    private static bool IsScopeRefusal(string body, string scope) =>
        string.IsNullOrWhiteSpace(body) || body.Contains($"'{scope}'", StringComparison.Ordinal)
        || body.Contains($"\\u0027{scope}\\u0027", StringComparison.OrdinalIgnoreCase);

    /// <summary>The scope the remote asks of a read of <paramref name="endpoint"/>, for the types whose scope a token may lack.</summary>
    private static string? ReadScopeOf(string endpoint) => endpoint switch
    {
        NocturneRemoteConstants.HeartRate or NocturneRemoteConstants.HeartRateOfEverySource => Scope.HeartRateRead,
        NocturneRemoteConstants.StepsOfEverySource => Scope.StepCountRead,
        NocturneRemoteConstants.SleepSessions => Scope.SleepRead,
        NocturneRemoteConstants.PatientInsulins => Scope.TherapyRead,
        NocturneRemoteConstants.PatientDevices => Scope.DevicesRead,
        _ => null,
    };

    private static bool IsTransportFailure(Exception ex) =>
        ex is HttpRequestException { StatusCode: null } or IOException or TimeoutException;

    private static string DescribeTransportFailure(Exception ex)
        => DescribeFailure(ex);

    internal static string DescribeFailure(Exception ex)
    {
        var detail = ex.GetBaseException().Message.Trim();
        return ColumnText.Cut(detail, 200);
    }

    /// <summary>
    ///     As much of a failed response's body as is worth quoting back to the tenant.
    /// </summary>
    /// <remarks>
    ///     The body ends up in the connector's last-error message and its logs, and the remote is the
    ///     tenant's own instance behind their own proxy — an error page that echoes the request would
    ///     otherwise put the bearer token there. The token is removed and the rest is clamped, since
    ///     what identifies the failure is at the front of the body.
    /// </remarks>
    internal static async Task<string> ReadFailureBodyAsync(
        HttpResponseMessage response,
        NocturneRemoteConnectorConfiguration config,
        CancellationToken ct)
    {
        const int maxQuotedBody = 200;

        var body = await response.Content.ReadAsStringAsync(ct);

        if (!string.IsNullOrEmpty(config.AccessToken))
            body = body.Replace(config.AccessToken, "[redacted]", StringComparison.Ordinal);

        return ColumnText.Cut(body, maxQuotedBody);
    }

    /// <summary>
    ///     The pages of a V4 paginated endpoint, newest first. <typeparamref name="T"/> spans both the
    ///     V4 records and the legacy models the publishers still take, which page identically.
    /// </summary>
    /// <remarks>
    ///     Each page is fetched under the retry budget, so a raised failure means the page did not
    ///     survive <see cref="BaseConnectorConfiguration.MaxRetryAttempts"/> attempts rather than one
    ///     unlucky moment. See <see cref="BaseConnectorService{TConfig}.FetchFailed"/>. Offset paging over
    ///     a newest-first list repeats a record for each one the remote stores in range mid-crawl, and
    ///     skips one for each it deletes above the crawl's position; nothing re-reads a skipped record
    ///     short of a cursor reset.
    ///     <para>
    ///     A V4 list refuses a range wider than <see cref="V4ApiLimits.MaxDateSpanDays"/>, so a wider
    ///     one is read a window at a time, newest window first. Both bounds are inclusive, so each
    ///     window ends a microsecond below the one above it: the remote stores times to the
    ///     microsecond, and a record on the boundary is read once, in the newer window, whichever way
    ///     its store rounds a bound finer than that.
    ///     </para>
    ///     <para>
    ///     A list that merges sources (<paramref name="timeOf"/> given) answers an empty page past
    ///     <see cref="V4ApiLimits.MaxMergedPageWindow"/> records on a remote that caps it, so a window
    ///     that answers one there, with records left, is read again from its first page with its upper
    ///     bound at the end of the millisecond of the oldest record served. A remote older than the cap
    ///     serves past it and is paged on. A record's time comes to the millisecond and the remote compares the
    ///     inclusive bound with the time it stores, so the bound covers every record of that
    ///     millisecond, and those records arrive twice; the publish is idempotent by id, and the
    ///     repeats are counted. A read that serves nothing older than the bound it asked under, or
    ///     anything newer, is a remote that ignores the bound or holds more than a window in one
    ///     millisecond, and fails rather than end as though the range were read.
    ///     </para>
    ///     <para>
    ///     Served newest first, a record from a millisecond before the lower bound's means the remote
    ///     ignores the bound and has already served everything above it, so the window ends there.
    ///     A remote that takes the bound never serves one.
    ///     </para>
    /// </remarks>
    private async IAsyncEnumerable<T[]> FetchPagesAsync<T>(
        string endpoint, DateTime? from, DateTime? to,
        NocturneRemoteConnectorConfiguration config,
        [EnumeratorCancellation] CancellationToken ct,
        Func<T, DateTime?>? timeOf = null,
        int? limit = null) where T : class
    {
        var widest = TimeSpan.FromDays(V4ApiLimits.MaxDateSpanDays);
        var top = to;
        while (from is { } floor && top is { } windowTop && windowTop - floor > widest)
        {
            await foreach (var page in FetchWindowAsync<T>(endpoint, windowTop - widest, windowTop, config, ct, timeOf, limit))
                yield return page;
            top = windowTop - widest - TimeSpan.FromMicroseconds(1);
        }

        await foreach (var page in FetchWindowAsync<T>(endpoint, from, top, config, ct, timeOf, limit))
            yield return page;
    }

    private async IAsyncEnumerable<T[]> FetchWindowAsync<T>(
        string endpoint, DateTime? from, DateTime? to,
        NocturneRemoteConnectorConfiguration config,
        [EnumeratorCancellation] CancellationToken ct,
        Func<T, DateTime?>? timeOf = null,
        int? limit = null) where T : class
    {
        var pageSize = limit ?? config.MaxCount;
        const int reachable = V4ApiLimits.MaxMergedPageWindow;
        var floor = from is { } lower ? RecordTime.AtMillisecond(lower) : (DateTime?)null;
        var offset = 0;
        var stepped = false;
        DateTime? oldest = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var page = await FetchOrFailAsync<PaginatedResponse<T>>(
                BuildPaginatedUrl(endpoint, from, to, pageSize, offset), endpoint, config, ct);

            // An envelope that parses supplies an empty page rather than a null one, so this is a
            // remote answering with the envelope and no page in it.
            if (page.Data == null)
                throw FetchFailed(endpoint, "response carried no page", ConnectorSyncReason.AnswerUnreadable);

            var items = page.Data.ToArray();
            if (items.Length == 0)
            {
                if (timeOf is null || offset < reachable)
                    yield break;

                var stepTo = oldest is { } served ? EndOfMillisecond(served) : (DateTime?)null;
                if (stepTo is null || stepTo >= to)
                    throw FetchFailed(endpoint, $"the remote serves no further than {reachable} records of a window and its window did not advance", ConnectorSyncReason.FetchFailed);

                to = stepTo;
                stepped = true;
                offset = 0;
                oldest = null;
                continue;
            }

            if (stepped && timeOf is not null && items.Any(i => timeOf(i) > to))
                throw FetchFailed(endpoint, $"the remote ignores the window, so records past the first {reachable} cannot be reached", ConnectorSyncReason.FetchFailed);

            yield return items;

            if (timeOf is not null)
            {
                oldest = items.Select(timeOf).OfType<DateTime>().Append(oldest ?? DateTime.MaxValue).Min();
                if (oldest < floor)
                    yield break;
            }

            var asked = timeOf is not null && offset < reachable
                ? Math.Min(pageSize, reachable - offset)
                : pageSize;
            offset += items.Length;
            if (offset >= page.Pagination.Total || items.Length < asked)
                yield break;
        }
    }

    private static DateTime EndOfMillisecond(DateTime at) =>
        RecordTime.AtMillisecond(at) + TimeSpan.FromMilliseconds(1) - TimeSpan.FromMicroseconds(1);

    /// <summary>
    ///     Legacy DeviceStatus pages from the v1 API of the remote instance through
    ///     <see cref="BackwardTimePager.PageAsync{T}"/>. The remote parses the created_at bound into
    ///     a time and compares it against each record's Mills, sorting newest-first by Mills, so a
    ///     bound admits exactly its own instant and the crawl steps on Mills. The created_at a remote
    ///     sends back is its save time on older servers, which on a bulk-loaded remote lies after
    ///     every reading and would pin the bound in place; it is read only when no row has Mills.
    /// </summary>
    private async IAsyncEnumerable<DeviceStatus[]> FetchV1DeviceStatusPagesAsync(
        DateTime? from, DateTime? to,
        NocturneRemoteConnectorConfiguration config,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var pages = BackwardTimePager.PageAsync<DeviceStatus>(
            from,
            to,
            config.MaxCount,
            BackwardTimePager.WidestPageSize(config.MaxCount),
            async (bound, count) =>
            {
                ct.ThrowIfCancellationRequested();
                var statuses = await FetchOrFailAsync<DeviceStatus[]>(
                    BuildV1DeviceStatusUrl(from, bound, count), V1DeviceStatusEndpoint, config, ct);
                return new TimePage<DeviceStatus>(statuses, statuses.Length);
            },
            OldestDeviceStatusTime,
            bound => bound,
            _logger,
            ConnectorSource,
            "devicestatus");

        await foreach (var page in pages)
            if (page.Length > 0)
                yield return page;
    }

    private static DateTime? DeviceStatusTime(DeviceStatus status) =>
        status.Mills > 0
            ? RepresentableInstant.Of(status.Mills)
            : UploaderTimestamp.ParseUtcDateTime(status.CreatedAt);

    private static DateTime? OldestDeviceStatusTime(DeviceStatus[] statuses)
    {
        var mills = statuses.Where(d => d.Mills > 0 && RepresentableInstant.Holds(d.Mills)).Select(d => (long?)d.Mills).Min();
        if (mills.HasValue)
            return mills.Value.ToUtcDateTime();

        return statuses
            .Select(d => UploaderTimestamp.ParseUtcDateTime(d.CreatedAt))
            .Where(dt => dt.HasValue)
            .Min();
    }

    private static string BuildPaginatedUrl(
        string endpoint, DateTime? from, DateTime? to, int limit, int offset)
    {
        // The crawl's low-water mark relies on newest first, so it is asked for by name.
        var url = $"{endpoint}{(endpoint.Contains('?') ? '&' : '?')}limit={limit}&offset={offset}&sort=timestamp_desc";

        if (from.HasValue)
            url += $"&from={from.Value.ToUniversalTime():o}";

        if (to.HasValue)
            url += $"&to={to.Value.ToUniversalTime():o}";

        return url;
    }

    private const string V1DeviceStatusEndpoint = "/api/v1/devicestatus.json";

    private static string BuildV1DeviceStatusUrl(DateTime? from, DateTime? to, int count)
    {
        var url = $"{V1DeviceStatusEndpoint}?count={count}";

        if (from.HasValue)
            url += $"&find[created_at][$gte]={from.Value.ToUniversalTime():o}";

        if (to.HasValue)
            url += $"&find[created_at][$lte]={to.Value.ToUniversalTime():o}";

        return url;
    }

    private void ResolveConfiguration(NocturneRemoteConnectorConfiguration config)
    {
        _resolvedBaseUrl = config.ResolveBaseUrl();

        _authHeaders = !string.IsNullOrEmpty(config.AccessToken)
            ? new Dictionary<string, string> { ["Authorization"] = $"Bearer {config.AccessToken}" }
            : null;
    }

    private string BuildAbsoluteUrl(string relativePath)
    {
        return _resolvedBaseUrl != null ? $"{_resolvedBaseUrl}{relativePath}" : relativePath;
    }
}
