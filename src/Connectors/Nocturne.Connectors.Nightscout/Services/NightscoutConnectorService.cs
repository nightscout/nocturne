using System.Runtime.ExceptionServices;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig> : BaseConnectorService<TConfig>
    where TConfig : NightscoutConnectorConfiguration
{
    // Starts as the startup defaults (from IConnectorRegistration); replaced with the
    // per-tenant config when EnsureAuthenticatedAsync runs at the start of a sync.
    // Per-instance, no concurrency: connectors are resolved into a fresh DI scope per
    // tenant sync, and SyncDataAsync is not invoked concurrently on the same instance.
    private TConfig _currentConfig;
    private string? _apiSecretHash;
    private NightscoutAddress? _address;
    private readonly RecordLookups _lookups;
    private readonly ITenantAccessor _tenant;

    public NightscoutConnectorServiceBase(
        HttpClient httpClient,
        IConnectorServerResolver<TConfig> serverResolver,
        ILogger logger,
        IRetryDelayStrategy retryDelayStrategy,
        IConnectorRegistration<TConfig> registration,
        RecordLookups lookups,
        ITenantAccessor tenant,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, timeProvider, publisher)
    {
        _currentConfig = registration?.Defaults ?? throw new ArgumentNullException(nameof(registration));
        _lookups = lookups;
        _tenant = tenant;
    }

    public override string ServiceName => "Nightscout";

    // A Nightscout instance is a full data export, so the initial sync (no prior data) imports the
    // source's entire history rather than the default bounded window — capping the first backfill
    // would silently drop older records. Catch-up syncs still resume from each type's own cursor.
    protected override DateTime? InitialSyncFloor => null;

    /// <summary>
    ///     Where a crawl with no lower bound stops: <see cref="NightscoutConnectorConfiguration.HistoryDays"/>
    ///     before now, or null for the source's first record. Only an open lower bound is given
    ///     one, so the limit shortens the backfill of a family with nothing stored and what such a
    ///     crawl left owed. A catch-up keeps its resume point however old, so an outage longer than
    ///     the limit loses nothing, and a sync of an explicit range is answered as asked.
    /// </summary>
    private DateTime? HistoryFloor(TConfig config) =>
        NightscoutConnectorConfiguration.HistoryStart(config.HistoryDays, Clock.GetUtcNow().UtcDateTime);


    private async Task<bool> AuthenticateWithConfigAsync(TConfig config, CancellationToken cancellationToken)
    {
        _currentConfig = config;
        _address = NightscoutAddress.Resolve(config.Url);
        _apiSecretHash = ApiSecretHeaderValue(config.ApiSecret);

        _logger.LogDebug(
            "[{ConnectorSource}] Authenticating with Nightscout at {Url} ({Credential})",
            ConnectorSource,
            _address.Origin,
            _apiSecretHash is null ? "no API secret" : "API secret");

        try
        {
            var headers = GetAuthHeaders();
            var response = await GetWithHeadersAsync(
                _address.For("/api/v1/entries.json?count=1"), headers, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);

                if (IsWafChallengePage(response, body))
                {
                    _logger.LogError(
                        "[{ConnectorSource}] Nightscout instance at {Url} is behind a WAF (e.g. Cloudflare) that is blocking API requests",
                        ConnectorSource,
                        _address.Origin);
                    TrackFailedAuthentication(
                        ConnectorSyncReason.SignInBlocked, "a firewall in front of Nightscout answered with a challenge page");
                    return false;
                }

                _logger.LogError(
                    "[{ConnectorSource}] Nightscout auth check returned HTTP {StatusCode}: {Body}",
                    ConnectorSource,
                    (int)response.StatusCode,
                    body);
                var leftOut = response.StatusCode == HttpStatusCode.Unauthorized
                              && _apiSecretHash is null && config.LeavesOutInstanceSecrets;
                TrackFailedAuthentication(
                    leftOut ? ConnectorSyncReason.OwnAddressNeedsOwnSecret : SignInReasonFor(response.StatusCode),
                    NightscoutMessages.ForStatus(
                        response.StatusCode, "the connection check", NightscoutRead.ConnectorProbe,
                        secretSent: _apiSecretHash is not null));
                return false;
            }

            TrackSuccessfulRequest();
            _logger.LogInformation(
                "[{ConnectorSource}] Successfully authenticated with Nightscout instance",
                ConnectorSource);
            return true;
        }
        catch (OutboundRefusedException ex) when (ex.IsFinal)
        {
            TrackRefusedRequest(ex, "The connection check");
            return false;
        }
        // A request that never got an answer says nothing about the credential, so it must not be
        // reported as one. DNS, a refused connection, dropped packets and a client timeout all land
        // here. OutboundRefusedException carries its own wording and names more than "unreachable"
        // can. A cancellation the caller asked for is the run being withdrawn, not a failure.
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            TrackFailedAuthentication(
                ex is OutboundRefusedException refused ? ConnectorFaults.ReasonOf(refused) : ConnectorSyncReason.SignInUnavailable,
                ex switch
                {
                    OutboundRefusedException => ex.Message,
                    HttpRequestException or OperationCanceledException => NightscoutMessages.Unreachable,
                    _ => NightscoutMessages.CheckFailed,
                });
            _logger.LogError(ex,
                "[{ConnectorSource}] Failed to connect to Nightscout instance at {Url}",
                ConnectorSource,
                _address.Origin);
            return false;
        }
    }

    /// <summary>
    ///     The sign-in reason for a status the connection check got. Nightscout sends 401 for a secret
    ///     it does not recognise or a missing one; a 403 is as likely to come from a firewall, proxy or IP
    ///     rule in front of the site (see <see cref="NightscoutMessages.Refused"/>).
    /// </summary>
    private static ConnectorSyncReason SignInReasonFor(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => ConnectorSyncReason.SignInSecretRefused,
        HttpStatusCode.Forbidden => ConnectorSyncReason.SignInBlocked,
        HttpStatusCode.NotFound => ConnectorSyncReason.SignInWrongAddress,
        _ => ConnectorSyncReason.SignInUnavailable,
    };

    protected override Task<bool> EnsureAuthenticatedAsync(
        TConfig config,
        CancellationToken cancellationToken) => AuthenticateWithConfigAsync(config, cancellationToken);

    /// <inheritdoc />
    protected override bool SignsInBeforeSync => true;

    /// <summary>
    ///     When the connector last read the site's whole profile history. A run without it, or one a
    ///     caller bounded, reads every document; any other reads the newest few
    ///     (<see cref="NightscoutProfileHistory"/>).
    /// </summary>
    private const string ProfileHistoryStamp = "ProfileHistory";

    /// <summary>
    ///     What a read of the profile history that did not reach its end is remembered as. Until
    ///     <see cref="LookUpAgainAfter"/> after it the syncs read the newest few.
    /// </summary>
    private const string ProfileHistoryCut = "profile history cut";

    /// <summary>
    ///     Each active family's point, a range's too: what the range leaves out above it is recorded as owed.
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TConfig config)
    {
        var activeTypes = ResolveActiveTypes(request, config);
        if (activeTypes.Contains(SyncDataType.Glucose))
            yield return ResumeFamily.Glucose;
        if (activeTypes.Overlaps(NightscoutTreatmentSwitches.Types))
            yield return ResumeFamily.Treatments;
        if (activeTypes.Contains(SyncDataType.DeviceStatus))
            yield return ResumeFamily.DeviceStatus;
        if (activeTypes.Contains(SyncDataType.Activity))
            yield return ResumeFamily.Activity;
    }

    protected override async Task<SyncResult> PerformSyncInternalAsync(
        SyncRequest request,
        TConfig config,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };
        _movedFinds = new FindAllowance();
        _spanFinds = new FindAllowance();
        _lookups.Prune(LookupSource, Clock.GetUtcNow().UtcDateTime);

        var activeTypes = ResolveActiveTypes(request, config);

        // On an open-ended catch-up (no explicit upper bound) glucose resolves its bound through
        // GlucoseFromAsync, and each other data type through ResumeFrom, from the request and its
        // own resume point. Explicit ranged syncs (request.To set, e.g. a manual re-import) honour
        // request.From/To as-is.
        var openEnded = request.To is null;
        var historyFloor = openEnded ? HistoryFloor(config) : null;

        DateTime? Floored(DateTime? from) => from ?? historyFloor;

        // Each data type below streams fetch-page → publish-page rather than accumulating
        // the whole range first: a multi-year backfill of a high-volume collection held in
        // one list has taken the process out with OutOfMemory, failing unrelated tenants'
        // publishes with it. Pages arrive newest first, so anything a broken crawl never
        // stored sits BELOW the newest stored record where an ordinary catch-up never
        // returns; see CrawlAndPublishAsync for how that history is resumed.
        if (activeTypes.Contains(SyncDataType.Glucose))
        {
            try
            {
                var glucoseFrom = await GlucoseFromAsync(request, "Glucose", cancellationToken);
                var (outcome, _) = await CrawlAndReconcileAsync(
                    Entries, glucoseFrom, request.To, openEnded,
                    (from, to, window) => FetchGlucosePagesAsync(Floored(from), to, window, cancellationToken),
                    p => PublishInBatchesAsync(p, config, cancellationToken),
                    config, cancellationToken);

                RecordPublishOutcome(result, SyncDataType.Glucose, outcome);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.Glucose, ex);
            }
        }

        // Nightscout serves every treatment type in one collection, so they are read as one batch. The store
        // writes of it only what is on, and says how many records of each type it wrote.
        if (activeTypes.Overlaps(NightscoutTreatmentSwitches.Types))
        {
            try
            {
                using var finds = new RecordFindAllowance(_logger, ConnectorSource);
                using var served = ServedRecords.Open((record, ct) => ServesRecordAsync(record, finds, ct));
                using var switchedOff = SwitchedOffRecords.Open(NightscoutTreatmentSwitches.Off(SupportedDataTypes, activeTypes));

                // The treatment cursor resolves to a bound rather than to an absent resume point:
                // with none stored it is this connector's own open first-sync start.
                var treatmentFrom = await ResumeFromAsync(request, () =>
                    ResumePointAsync("Treatments", request.Resume.Point(ResumeFamily.Treatments), cancellationToken,
                        request.Resume.IsEstimate(ResumeFamily.Treatments)));

                SyncDataType[] leftOut = [.. NightscoutTreatmentSwitches.All.Where(type => SupportedDataTypes.Contains(type) && !activeTypes.Contains(type))];
                await OwePartsAsync("Treatments", leftOut, request.To, TreatmentsFullReconcileWindow, cancellationToken);
                foreach (var type in leftOut)
                    await EndWaitAsync(type, cancellationToken);

                var (outcome, recent) = await CrawlAndReconcileAsync(
                    Treatments, treatmentFrom, request.To, openEnded,
                    (from, to, window) => FetchTreatmentPagesAsync(Floored(from), to, window, cancellationToken),
                    p => PublishInBatchesAsync(p, config, cancellationToken),
                    config, cancellationToken);

                if (openEnded && outcome.Success)
                    outcome = outcome.Plus(await RecheckOpenSpansAsync(recent, config, cancellationToken));
                if (openEnded && outcome.Success)
                    outcome = outcome.Plus(await RecheckClosedSpansAsync(recent, config, cancellationToken));

                foreach (var type in NightscoutTreatmentSwitches.Types.Where(activeTypes.Contains))
                    RecordPublishOutcome(result, type, outcome with
                    {
                        Count = switchedOff.WrittenOf(RecordsWhere(switches => switches.Contains(type))) ?? outcome.Count,
                    });

                if (outcome.Success)
                {
                    foreach (var type in NightscoutTreatmentSwitches.All.Where(activeTypes.Contains))
                    {
                        if (await CrawlOwedTreatmentsAsync(type, recent?.Served, Floored, config, cancellationToken) is var owed && owed is not { Success: true, Count: 0 })
                            RecordPublishOutcome(result, type, owed);
                    }
                }
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.Treatments, ex);
            }
        }

        if (activeTypes.Contains(SyncDataType.Profiles))
        {
            try
            {
                await SyncProfilesAsync(result, activeTypes, openEnded, config, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.Profiles, ex);
            }
        }

        if (activeTypes.Contains(SyncDataType.DeviceStatus))
        {
            try
            {
                var deviceStatusFrom = await ResumeFromAsync(request, () =>
                    ResumePointAsync("DeviceStatus", request.Resume.Point(ResumeFamily.DeviceStatus), cancellationToken));

                var servesAaps4 = false;
                var (outcome, _) = await CrawlAndReconcileAsync(
                    DeviceStatuses, deviceStatusFrom, request.To, openEnded,
                    (from, to, window) => FetchReconciledPagesAsync(
                        Floored(from), to, window, "devicestatus", d => d.CreatedAt, "FetchDeviceStatus",
                        status => servesAaps4 |= IsOfAaps4(status), cancellationToken),
                    p => PublishByRouteAsync(p, config, cancellationToken),
                    config, cancellationToken);

                RecordPublishOutcome(result, SyncDataType.DeviceStatus, outcome);
                await RecordAapsSettingsAsync(config, servesAaps4, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.DeviceStatus, ex);
            }
        }
        else if (!EnabledTypes(config).Contains(SyncDataType.DeviceStatus))
        {
            await RememberAapsSettingsAsync(uploaded: false, notPermitted: null, cancellationToken);
        }

        if (activeTypes.Contains(SyncDataType.Food))
        {
            try
            {
                var foods = await FetchFoodAsync(cancellationToken);
                await PublishRecordTypeAsync(result, activeTypes,
                    foods.ToList(), config, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.Food, ex);
            }
        }

        if (activeTypes.Contains(SyncDataType.Activity))
        {
            try
            {
                var activityFrom = await ResumeFromAsync(request, () =>
                    ResumePointAsync("Activity", request.Resume.Point(ResumeFamily.Activity), cancellationToken));

                var (outcome, _) = await CrawlAndReconcileAsync(
                    Activities, activityFrom, request.To, openEnded,
                    (from, to, window) => FetchReconciledPagesAsync(
                        Floored(from), to, window, "activity", a => a.CreatedAt, "FetchActivity",
                        a => a.DataSource = ConnectorSource, cancellationToken),
                    p => PublishByRouteAsync(p, config, cancellationToken),
                    config, cancellationToken);

                RecordPublishOutcome(result, SyncDataType.Activity, outcome);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.Activity, ex);
            }
        }

        return result;
    }

    /// <summary>The record types <paramref name="chosen"/> picks by the switches they are stored by.</summary>
    private HashSet<Type> RecordsWhere(Func<IReadOnlyList<SyncDataType>, bool> chosen) =>
        [.. NightscoutTreatmentSwitches.Of(SupportedDataTypes).Where(record => chosen(record.Value)).Select(record => record.Key)];

    /// <summary>
    ///     Stores what came while <paramref name="type"/> was off, and nothing else of the same treatments: their other
    ///     records were stored at the time, and a person can have changed them since.
    /// </summary>
    private async Task<PagedCrawlOutcome> CrawlOwedTreatmentsAsync(
        SyncDataType type, IReadOnlyDictionary<string, DateTime>? served, Func<DateTime?, DateTime?> floored, TConfig config,
        CancellationToken cancellationToken)
    {
        using var others = SwitchedOffRecords.Open(
            RecordsWhere(switches => !switches.Contains(type)).Append(typeof(StateSpan)).ToHashSet());
        if (!await DeleteGoneMeanwhileAsync(type, served, cancellationToken))
            return new PagedCrawlOutcome(0, true);

        var outcome = await CrawlOwedPartsAsync(
            "Treatments", type,
            (from, to) => FetchTreatmentPagesAsync(floored(from), to, null, cancellationToken),
            TreatmentTime,
            page => PublishInBatchesAsync(page, config, cancellationToken),
            config.MaxCount, cancellationToken);
        if (await OwedPartsFromAsync("Treatments", type, cancellationToken) is null)
            await EndWaitAsync(type, cancellationToken);
        return outcome with { Count = others.WrittenOf(RecordsWhere(switches => switches.Contains(type))) ?? outcome.Count };
    }

    private async Task EndWaitAsync(SyncDataType type, CancellationToken cancellationToken)
    {
        if (await ResumeStampAsync(WaitKey(type), cancellationToken) is not null)
            await SetResumeStampAsync(WaitKey(type), null, cancellationToken);
    }

    /// <summary>
    ///     Deletes the records of <paramref name="type"/> that the source deleted while the type was off, as far back as
    ///     its gap goes. An app that edits a dose deletes it and sends it again, so without this the dose would be
    ///     stored twice once the gap is crawled.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <param name="served">What the sync read already (<see cref="RecentRecords{T}.Served"/>).</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>
    /// False when the source did not say of each what became of it, so the gap has to wait for a later sync. It waits
    /// no longer than <see cref="GoneMeanwhileWait"/>: a dose stored twice days ago weighs less than none of the gap.
    /// </returns>
    private async Task<bool> DeleteGoneMeanwhileAsync(
        SyncDataType type, IReadOnlyDictionary<string, DateTime>? served, CancellationToken cancellationToken)
    {
        if (await OwedPartsFromAsync("Treatments", type, cancellationToken) is not { } from || Publisher is not { IsAvailable: true } publisher)
            return true;

        // What was stored before the type was turned off ends here; above it the gap itself is read.
        var until = from + TreatmentsFullReconcileWindow + CatchUpOverlap;
        var window = new RecentRecords<Treatment>(from, Full: false, TreatmentTime, TreatmentKeys);
        await foreach (var _ in FetchTreatmentPagesAsync(from, until + ReconcileReadMargin, window, cancellationToken))
        {
        }

        var read = new Dictionary<string, DateTime>(window.Served);
        foreach (var (key, at) in served ?? new Dictionary<string, DateTime>())
            read.TryAdd(key, at);
        var gone = await DeleteGoneUpstreamAsync(
            TreatmentsGoneUpstream(publisher), from, read, window.Unreadable, [], new HashSet<string>(), full: false, cancellationToken, until);
        var waitKey = WaitKey(type);
        var since = await ResumeStampAsync(waitKey, cancellationToken);
        var now = Clock.GetUtcNow().UtcDateTime;
        if (gone is null && (since is null || now - since < GoneMeanwhileWait))
        {
            if (since is null)
                await SetResumeStampAsync(waitKey, now, cancellationToken);
            _logger.LogWarning(
                "[{ConnectorSource}] What came while {Type} was off waits: the source did not say which stored records it deleted meanwhile",
                ConnectorSource, type);
            return false;
        }

        if (gone is null)
            _logger.LogWarning(
                "[{ConnectorSource}] Reading what came while {Type} was off, though the source did not say which stored records it deleted meanwhile; one it sent again can be stored twice",
                ConnectorSource, type);
        return true;
    }

    /// <summary>
    ///     The resume stamp of when <see cref="DeleteGoneMeanwhileAsync"/> first had to wait for the gap of
    ///     <paramref name="type"/>. It stands until the gap is read, which can take several syncs.
    /// </summary>
    private static string WaitKey(SyncDataType type) => $"{TreatmentsFullReconcileKey}.Wait.{type}";

    private static readonly TimeSpan GoneMeanwhileWait = TimeSpan.FromDays(1);

    /// <summary>
    ///     Upper bound for the first page of a paginated fetch. Nightscout applies an
    ///     implicit recency window (roughly the last four days) to any query carrying no
    ///     date filter at all, so a fully unbounded first page silently truncates a
    ///     full-history backfill — the short page then reads as end-of-history to the
    ///     pagination loop. Anchoring the bound to "now" keeps every request explicitly
    ///     dated; requests that already carry a bound pass through unchanged.
    /// </summary>
    internal static DateTime? AnchorUnboundedFetch(DateTime? from, DateTime? to, DateTime now) =>
        from is null && to is null ? now : to;

    /// <summary>
    ///     Streams a paginated Nightscout collection newest-first through
    ///     <see cref="BackwardTimePager.PageAsync{T}"/>, widening a crowded page up to
    ///     <see cref="BackwardTimePager.WidestPageSize"/>.
    /// </summary>
    /// <param name="from">Optional inclusive lower bound.</param>
    /// <param name="to">Optional inclusive upper bound; anchored to now when both bounds are open.</param>
    /// <param name="buildUrl">Builds the request URL for the given bounds and count.</param>
    /// <param name="oldestOf">Extracts the oldest record time from a page, or null when the page has no usable times.</param>
    /// <param name="admittedThrough">The latest record time the URL built for a bound admits.</param>
    /// <param name="collection">The Nightscout collection paged, for logging.</param>
    /// <param name="operationName">Operation label for fetch logging.</param>
    /// <param name="take">
    ///     Told what each request served, before the page is yielded: <see cref="TakeCrawled{T}"/> for a crawl.
    /// </param>
    /// <param name="keep">Optional page filter; pagination still steps on the unfiltered page.</param>
    /// <param name="reader">The read the pages belong to; one of its own when null.</param>
    private async IAsyncEnumerable<T[]> FetchPagesAsync<T>(
        DateTime? from,
        DateTime? to,
        Func<DateTime?, DateTime?, int, string> buildUrl,
        Func<T[], DateTime?> oldestOf,
        Func<DateTime, DateTime> admittedThrough,
        string collection,
        string operationName,
        Action<Served<T>> take,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Func<T[], T[]>? keep = null,
        NightscoutDocumentReader<T>? reader = null)
        where T : ProcessableDocumentBase
    {
        reader ??= new NightscoutDocumentReader<T>();
        var pages = BackwardTimePager.PageAsync<T>(
            from,
            AnchorUnboundedFetch(from, to, Clock.GetUtcNow().UtcDateTime),
            _currentConfig.MaxCount,
            BackwardTimePager.WidestPageSize(_currentConfig.MaxCount),
            async (bound, count) =>
            {
                // A failed fetch throws, since it is not the end of the range (FetchFailed).
                var served = await FetchDocumentsAsync(buildUrl(from, bound, count), operationName, cancellationToken, reader);
                take(served);
                return new TimePage<T>(served.Documents, served.Count);
            },
            oldestOf,
            admittedThrough,
            _logger,
            ConnectorSource,
            collection);

        await foreach (var page in pages)
        {
            var kept = keep is null ? page : keep(page);
            if (kept.Length > 0)
                yield return kept;
        }
    }

    private static DateTime? EntryTime(Entry entry) =>
        entry.Mills > 0 ? RepresentableInstant.Of(entry.Mills) : null;

    private static DateTime? OldestEntryTime(Entry[] page) => page.Select(EntryTime).Min();

    private static DateTimeOffset? ParseCreatedAt(string? createdAt) =>
        UploaderTimestamp.TryParse(createdAt, out var parsed) ? parsed : null;

    /// <summary>
    ///     Pages a created_at collection inside the <see cref="BackwardTimePager.CreatedAtOffsetEnvelope"/>.
    ///     The filter's ceiling is the anchor the fetch bound was widened from, so an unbounded
    ///     backfill still stops at "now" rather than importing a future-dated device clock.
    /// </summary>
    private IAsyncEnumerable<T[]> FetchCreatedAtPagesAsync<T>(
        DateTime? from,
        DateTime? to,
        string collection,
        Func<T, string?> createdAtOf,
        string operationName,
        CancellationToken cancellationToken,
        Action<Served<T>> take,
        Action<T[]>? observe = null,
        NightscoutDocumentReader<T>? reader = null)
        where T : ProcessableDocumentBase
    {
        var anchoredTo = AnchorUnboundedFetch(from, to, Clock.GetUtcNow().UtcDateTime);

        return FetchPagesAsync<T>(
            from - BackwardTimePager.CreatedAtOffsetEnvelope,
            anchoredTo + BackwardTimePager.CreatedAtOffsetEnvelope,
            (pageFrom, pageTo, count) => BuildCreatedAtUrl(collection, pageFrom, pageTo, count),
            page => BackwardTimePager.OldestWrittenCreatedAt(page, createdAtOf),
            BackwardTimePager.CreatedAtAdmittedThrough,
            collection,
            operationName,
            take,
            cancellationToken,
            page =>
            {
                observe?.Invoke(page);
                return page.Where(item => BackwardTimePager.CreatedAtWithin(createdAtOf(item), from, anchoredTo)).ToArray();
            },
            reader);
    }

    /// <summary>
    ///     Takes what a crawl's request served before its page is published: its unreadable documents are counted
    ///     (<see cref="CountUnreadable{T}"/>) and held as present in <paramref name="recent"/>.
    /// </summary>
    private void TakeCrawled<T>(Served<T> served, string operation, RecentRecords<T>? recent)
        where T : ProcessableDocumentBase
    {
        CountUnreadable(served, operation);
        recent?.CollectUnreadable(served.Unreadable);
    }

    /// <param name="recent">
    ///     Collects every page the read returns. Entries are read on their own time with no margin, so
    ///     the read may reach below <paramref name="from"/> (<see cref="RecentRecords{T}.ExtendsReadFrom"/>);
    ///     only entries from <paramref name="from"/> on are yielded to publish, less the copies that do not
    ///     apply in the read so far (<see cref="NightscoutDocumentReader{T}.Applies"/>).
    /// </param>
    private IAsyncEnumerable<Entry[]> FetchGlucosePagesAsync(
        DateTime? from, DateTime? to, RecentRecords<Entry>? recent, CancellationToken cancellationToken)
    {
        var readFrom = recent is not null && recent.ExtendsReadFrom(from) ? recent.ReadFrom : from;
        var reader = new NightscoutDocumentReader<Entry>();
        const string operation = "FetchGlucosePages";

        return FetchPagesAsync<Entry>(
            readFrom, to, BuildEntriesUrl, OldestEntryTime, bound => bound, "entries", operation,
            served => TakeCrawled(served, operation, recent),
            cancellationToken,
            keep: page =>
            {
                foreach (var entry in page)
                    entry.DataSource = ConnectorSource;
                recent?.Collect(page);
                page = [.. page.Where(reader.Applies)];
                return readFrom == from ? page : page.Where(e => EntryTime(e) is not { } at || at >= from).ToArray();
            },
            reader);
    }

    /// <summary>The treatments' pages, as <see cref="FetchReconciledPagesAsync{T}"/> reads them.</summary>
    private IAsyncEnumerable<Treatment[]> FetchTreatmentPagesAsync(
        DateTime? from, DateTime? to, RecentRecords<Treatment>? recent, CancellationToken cancellationToken) =>
        FetchReconciledPagesAsync(
            from, to, recent, "treatments", t => t.CreatedAt, "FetchTreatments",
            t => t.DataSource = ConnectorSource, cancellationToken);

    /// <summary>
    ///     A created_at collection's pages for <see cref="CrawlAndReconcileAsync{T}"/>, each record passed to
    ///     <paramref name="stamp"/> as it arrives. <paramref name="recent"/> collects every page the read
    ///     returns, before the crawl's window is applied. A full reconcile may reach below
    ///     <paramref name="from"/> (<see cref="RecentRecords{T}.ExtendsReadFrom"/>); only records
    ///     from <paramref name="from"/> on are yielded to publish, less the copies that do not apply in the read
    ///     so far (<see cref="NightscoutDocumentReader{T}.Applies"/>).
    /// </summary>
    private async IAsyncEnumerable<T[]> FetchReconciledPagesAsync<T>(
        DateTime? from, DateTime? to, RecentRecords<T>? recent, string collection, Func<T, string?> createdAtOf,
        string operationName, Action<T> stamp, [EnumeratorCancellation] CancellationToken cancellationToken)
        where T : ProcessableDocumentBase
    {
        var readFrom = recent is { Full: true } && recent.ExtendsReadFrom(from) ? recent.ReadFrom : from;
        var reader = new NightscoutDocumentReader<T>();

        await foreach (var page in FetchCreatedAtPagesAsync<T>(
            readFrom, to, collection, createdAtOf, operationName, cancellationToken,
            served => TakeCrawled(served, operationName, recent),
            observe: raw =>
            {
                foreach (var record in raw)
                    stamp(record);
                recent?.Collect(raw);
            },
            reader))
        {
            var kept = readFrom == from ? page : page.Where(r => BackwardTimePager.CreatedAtWithin(createdAtOf(r), from, to)).ToArray();
            kept = [.. kept.Where(reader.Applies)];
            if (kept.Length > 0)
                yield return kept;
        }
    }

    /// <summary>
    ///     How far below the crawl's resume point every catch-up reconciles. A created_at read already
    ///     reaches <see cref="BackwardTimePager.CreatedAtOffsetEnvelope"/> below it for offset-written
    ///     values, so this window plus <see cref="ReconcileReadMargin"/> stays inside what it downloads
    ///     anyway. The entries read has no such margin and is extended by it
    ///     (<see cref="FetchGlucosePagesAsync"/>).
    /// </summary>
    private static readonly TimeSpan RecentReconcileWindow = TimeSpan.FromHours(12);

    /// <summary>
    ///     The window a full treatment reconcile covers, reading this far back past the crawl when it must.
    /// </summary>
    private static readonly TimeSpan TreatmentsFullReconcileWindow = TimeSpan.FromHours(24);

    /// <summary>
    ///     The window a full entries reconcile covers, as <see cref="TreatmentsFullReconcileWindow"/>. An
    ///     edit or a delete upstream of a reading up to this old reaches the store.
    /// </summary>
    private static readonly TimeSpan EntriesFullReconcileWindow = TimeSpan.FromHours(72);

    /// <summary>
    ///     How far below now a full window widens at most, to start no later than the partial one would
    ///     (<see cref="RecentRecordsForAsync{T}"/>), and so how far back a crawl may hold a copy back
    ///     (<see cref="RecentRecords{T}.HoldsCopies"/>).
    /// </summary>
    /// <remarks>
    ///     A window keeps every record it reads for the whole sync, and the crawl streams its pages so that a long
    ///     catch-up is never held in one list (<see cref="PerformSyncInternalAsync"/>). Past this a catch-up keeps the
    ///     crawl and the running-set rule (<see cref="IdentifierCopies"/>).
    /// </remarks>
    private static readonly TimeSpan WideningLimit = TimeSpan.FromDays(7);

    /// <summary>How long after a full reconcile the next catch-up runs another.</summary>
    private static readonly TimeSpan FullReconcileEvery = TimeSpan.FromHours(1);

    /// <summary>
    ///     The resume-state keys each family's last full reconcile time is kept under. No crawled
    ///     collection is named either.
    /// </summary>
    private const string TreatmentsFullReconcileKey = "TreatmentsFullReconcile";

    /// <inheritdoc cref="TreatmentsFullReconcileKey"/>
    private const string EntriesFullReconcileKey = "EntriesFullReconcile";

    /// <inheritdoc cref="TreatmentsFullReconcileKey"/>
    private const string ActivityFullReconcileKey = "ActivityFullReconcile";

    /// <remarks>The treatment stamp schedules the treatment batch, which every treatment type shares.</remarks>
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        new Dictionary<string, IReadOnlyCollection<SyncDataType>>
        {
            [TreatmentsFullReconcileKey] = NightscoutTreatmentSwitches.Types,
            [EntriesFullReconcileKey] = [SyncDataType.Glucose],
            [ActivityFullReconcileKey] = [SyncDataType.Activity],
            [ProfileHistoryStamp] = [SyncDataType.Profiles],
        };

    /// <summary>
    ///     How much further back than the window the read reaches, and how far either side of a
    ///     stored time a lookup searches beyond <see cref="BackwardTimePager.CreatedAtOffsetEnvelope"/>. A row near the window's
    ///     edge can have a stored time slightly off its created_at.
    /// </summary>
    private static readonly TimeSpan ReconcileReadMargin = TimeSpan.FromHours(1);

    /// <summary>
    ///     The most stored records of one collection a sync looks up by id to delete them; past this it deletes none
    ///     and only looks for moved ones (<see cref="FindMovedAsync"/>).
    /// </summary>
    private const int MaxLookupsPerSync = 10;

    /// <summary>
    ///     How many missing records of one collection a sync may delete whatever their share of the window, so a
    ///     sparse window can lose one. Past this, missing more than a fifth of the window deletes
    ///     none: that reads as a source answering short, not as edits.
    /// </summary>
    private const int FewMissing = 3;

    private static readonly TimeSpan LookUpAgainAfter = TimeSpan.FromHours(6);

    /// <summary>
    ///     What a catch-up's read of one collection returned from <see cref="ReadFrom"/> on, for
    ///     <see cref="PublishUncrawledAsync{T}"/>, and for the delete pass and the open-span recheck,
    ///     which match stored rows against <see cref="Served"/>.
    /// </summary>
    /// <param name="Full">Whether this is the hourly full reconcile, which may extend the read.</param>
    /// <param name="TimeOf">The time the collection is read and crawled on.</param>
    /// <param name="KeysOf">The keys a stored row can be matched to a served record by; none are kept when null.</param>
    private sealed record RecentRecords<T>(
        DateTime WindowStart, bool Full, Func<T, DateTime?> TimeOf, Func<T, IEnumerable<string?>>? KeysOf = null)
        where T : ProcessableDocumentBase
    {
        public DateTime ReadFrom => WindowStart - ReconcileReadMargin;

        private bool _windowRead;

        /// <summary>
        ///     Whether a read from <paramref name="from"/> reaches down to <see cref="ReadFrom"/>. Only the first read
        ///     of the window does, and only when it starts above it: that read, the sync's catch-up, takes the whole
        ///     window, so a gap read after it starts where the gap does, and nothing is downloaded and held twice.
        /// </summary>
        public bool ExtendsReadFrom(DateTime? from)
        {
            // Stryker disable once Equality : a read from exactly ReadFrom reads the same bound whether or not it extends
            var extends = !_windowRead && from > ReadFrom;
            _windowRead = true;
            return extends;
        }

        public List<T> Records { get; } = [];

        /// <summary>
        ///     Each key of a record as the source served it, under <see cref="LegacyIdCase.Stored"/> as the
        ///     stored rows it is matched to hold it, with the record's time. The first record
        ///     served keeps its time, and insertion order is kept because the canary is the first key of
        ///     its kind. A publish rewrites a record's id to the one it is stored under, which the source
        ///     does not know, so a match against the source reads this and never <see cref="Records"/>.
        /// </summary>
        public Dictionary<string, DateTime> Served { get; } = [];

        /// <summary>A copy of each treatment with a sync identifier as it was read, for a second publish: the first rewrites the record.</summary>
        public List<Treatment> SyncKeyed { get; } = [];

        /// <summary>
        ///     The <see cref="IdentifierCopies"/> of the whole read, which are served but not published again. A
        ///     collection without them leaves this null.
        /// </summary>
        public IdentifierCopies? Copies { get; init; }

        /// <summary>
        ///     The keys of the documents the read served that could not be read, under
        ///     <see cref="LegacyIdCase.Stored"/>. The source holds them, so a stored row under one is not gone.
        /// </summary>
        public HashSet<string> Unreadable { get; } = new(StringComparer.Ordinal);

        /// <summary>
        ///     The treatments the read served with a dose that could not be read, each with the <c>_id</c> the source
        ///     served it under, which a publish rewrites.
        /// </summary>
        public List<(Treatment Treatment, string SourceId, DateTime At)> WithUnreadDose { get; } = [];

        public void CollectUnreadable(IReadOnlyList<JsonElement> documents)
        {
            foreach (var document in documents)
            {
                Unreadable.UnionWith(NightscoutConnectorServiceBase<TConfig>.KeysOf(document).Select(key => LegacyIdCase.Stored(key)!));
                Copies?.Serve(UpstreamText.Of(document, "_id"));
            }
        }

        /// <summary>The newest time the read has returned.</summary>
        private DateTime? _newest;

        public void Collect(IReadOnlyCollection<T> page)
        {
            Copies?.Read(page);
            foreach (var record in page.Where(r => TimeOf(r) is not { } at || at >= ReadFrom))
            {
                Records.Add(record);
                if (record is Treatment { Id.Length: > 0, SyncIdentifier.Length: > 0 } keyed)
                    SyncKeyed.Add(keyed.ShallowCopy());
                if (TimeOf(record) is not { } at)
                    continue;

                _newest = TimeBounds.Later(_newest, at);
                if (record is Treatment { Id: { Length: > 0 } id, UnreadDoses: not UnreadDoses.None } unread)
                    WithUnreadDose.Add((unread, id, at));
                foreach (var key in KeysOf?.Invoke(record) ?? [])
                {
                    if (key is { Length: > 0 })
                        Served.TryAdd(LegacyIdCase.Stored(key)!, at);
                }
            }
        }

        /// <summary>
        ///     Whether the crawl may hold back a record that <see cref="IdentifierCopies.NamesAnother"/>: the family
        ///     holds a reach mark, and the window the next sync reads below this crawl's start lies within
        ///     <see cref="WideningLimit"/> (<see cref="RecentRecordsForAsync{T}"/>).
        /// </summary>
        public bool HoldsCopies { get; init; }

        /// <summary>
        ///     Whether the recent publish takes a record the crawl reads rather than the crawl. One in the
        ///     overlap a catch-up starts with is most likely stored, and the crawl writes what it reads over
        ///     the stored record, so would undo an edit made in Nocturne that did not reach the source. One
        ///     that <see cref="IdentifierCopies.NamesAnother"/> may have its <c>_id</c> copy on a later page,
        ///     and only the whole read tells (<see cref="Copies"/>).
        /// </summary>
        /// <remarks>
        ///     What the crawl holds back is published in the same sync whatever the crawl's outcome
        ///     (<see cref="CrawlHoldingBackAsync{T}"/>), but the store can refuse that publish, and the crawl's marks
        ///     step past what it held, so a copy is held only where the next sync is sure to read it again. That
        ///     sync resumes from <see cref="BaseConnectorService{TConfig}.ResumePointAsync"/>: the newest record stored
        ///     or crawled, less <see cref="BaseConnectorService{TConfig}.CatchUpOverlap"/>. This sync stores and crawls
        ///     nothing newer than its read returned, so that is no later than the newest record read, less the
        ///     overlap, or than where this sync crawled from. The family holds a reach mark
        ///     (<see cref="HoldsCopies"/>), so the next window reads <see cref="RecentReconcileWindow"/> and the margin
        ///     below its resume point at least: from <see cref="NextReadFromAtMost"/> on, which this window reads too.
        ///     That holds while the next sync runs before <see cref="WideningLimit"/> passes the copy. A copy below
        ///     that keeps the crawl, as <see cref="IdentifierCopies"/> states.
        /// </remarks>
        public bool TakesFromCrawl(T record, DateTime crawledFrom)
        {
            if (record.Id is not { Length: > 0 } || TimeOf(record) is not { } at)
                return false;

            // Stryker disable once Equality : the read starts a reconcile window below the crawl, so the two are never equal
            var readReachesCrawl = crawledFrom >= ReadFrom;
            return (readReachesCrawl && at >= crawledFrom && at <= crawledFrom + CatchUpOverlap)
                || (HoldsCopies && IdentifierCopies.NamesAnother(record) && at >= NextReadFromAtMost(crawledFrom));
        }

        /// <summary>The latest start of the next sync's read, as <see cref="TakesFromCrawl"/> derives it.</summary>
        private DateTime NextReadFromAtMost(DateTime crawledFrom) =>
            RecentWindowStart(TimeBounds.Later(crawledFrom, _newest - CatchUpOverlap)) - ReconcileReadMargin;

        /// <summary>
        ///     The records the recent publish takes, less the <see cref="Copies"/>, one per stored id (the first
        ///     read): those the crawl <paramref name="held"/> back and, when <paramref name="crawledFrom"/> is given
        ///     because every crawl succeeded, the identified records below it.
        /// </summary>
        public List<T> Uncrawled(DateTime? crawledFrom, IReadOnlySet<T> held) => Records.Where(r =>
        {
            // Stryker disable once Equality : the crawl holds back an identified record at crawledFrom whenever the read reaches it
            var below = TimeOf(r) < crawledFrom;
            return ((r.Id is { Length: > 0 } && below) || held.Contains(r)) && Copies?.Shadows(r) != true;
        }).DistinctBy(r => LegacyIdCase.Stored(r.Id)).ToList();
    }

    /// <summary>
    ///     The treatments of the read that may hold what the sync just took from the store. The store keeps the newest of
    ///     the documents with one sync identifier, so when that one is deleted, re-typed or marked invalid, another is what
    ///     the source still holds of the dose. After a delete, whose document was not read, these are all with a sync
    ///     identifier; otherwise those that share theirs.
    /// </summary>
    private static List<Treatment> OtherDocuments(RecentRecords<Treatment> recent, bool deleted) =>
    [
        .. recent.SyncKeyed.Where(t => recent.Copies?.Shadows(t) != true)
            .GroupBy(t => t.SyncIdentifier, StringComparer.Ordinal)
            .Where(documents => deleted || documents.Skip(1).Any())
            .SelectMany(documents => documents),
    ];

    /// <summary>The partial window's start, <see cref="RecentReconcileWindow"/> below the crawl's resume point.</summary>
    private static DateTime RecentWindowStart(DateTime crawlFrom) => crawlFrom - RecentReconcileWindow;

    /// <summary>
    ///     Publishes what the read returned below the crawl's resume point. The crawl resumes from the
    ///     newest stored time, so a record that reaches the source after a newer one is never crawled:
    ///     CGM readings backfilled after a signal loss, back-dated treatments, uploads from an offline
    ///     phone, activity a health app syncs hours late. Above that point it publishes what the crawl left
    ///     to it (<see cref="RecentRecords{T}.TakesFromCrawl"/>).
    /// </summary>
    /// <param name="held">What the crawl held back (<see cref="CrawledPublish{T}.Held"/>).</param>
    /// <param name="crawledFrom">
    ///     The crawl's own lower bound; it already published the rest of what lies above. Null after a crawl that
    ///     failed, when only what it held back is published (<see cref="RecentRecords{T}.Uncrawled"/>).
    /// </param>
    /// <returns>
    ///     How many records were written, not how many were compared. It publishes in pages of
    ///     <c>MaxCount</c>, as the crawl does. A page the store refuses is published again one record at a time, so
    ///     one record it always refuses takes no other with it. The outcome is a failure when any record was
    ///     refused, and the publish ends at a page of which the store accepted no record; a record it already
    ///     holds counts as accepted.
    /// </returns>
    private async Task<PagedCrawlOutcome> PublishUncrawledAsync<T>(
        RecentRecords<T> recent,
        IReadOnlySet<T> held,
        DateTime? crawledFrom,
        TConfig config,
        CancellationToken cancellationToken)
        where T : ProcessableDocumentBase
    {
        // An unavailable publisher is not a failed sync here, but the recent publish reports it as one.
        if (Publisher is not { IsAvailable: true })
            return new PagedCrawlOutcome(0, true);

        return await PublishRecentAsync(recent.Uncrawled(crawledFrom, held), config, cancellationToken);
    }

    /// <summary>
    ///     Publishes <paramref name="records"/> under the recent publish's rule, as
    ///     <see cref="PublishUncrawledAsync{T}"/> states.
    /// </summary>
    private async Task<PagedCrawlOutcome> PublishRecentAsync<T>(
        IReadOnlyList<T> records, TConfig config, CancellationToken cancellationToken)
        where T : ProcessableDocumentBase
    {
        var written = 0;
        var refused = false;
        foreach (var page in records.Chunk(config.MaxCount))
        {
            if (await PublishRecentByRouteAsync(page, config, cancellationToken) is { } count)
            {
                written += count;
                continue;
            }

            var accepted = false;
            foreach (var record in page)
            {
                if (await PublishRecentByRouteAsync([record], config, cancellationToken) is { } one)
                {
                    accepted = true;
                    written += one;
                }
                else
                {
                    refused = true;
                    // Stryker disable once Statement,String : a log line
                    _logger.LogWarning("The store refused {RecordType} {RecordId}", typeof(T).Name, record.Id);
                }
            }

            if (!accepted)
                return new PagedCrawlOutcome(written, false);
        }

        return new PagedCrawlOutcome(written, !refused);
    }

    /// <summary>
    ///     The crawl's publish of a page, less the records <see cref="RecentRecords{T}.TakesFromCrawl"/> names. The
    ///     crawl still reads them, so its progress reaches past them, and <see cref="PublishUncrawledAsync{T}"/>
    ///     writes them after it (<see cref="CrawlHoldingBackAsync{T}"/>).
    /// </summary>
    private sealed class CrawledPublish<T>(
        Func<T[], Task<bool>> publishAsync, RecentRecords<T>? recent, DateTime? crawledFrom)
        where T : ProcessableDocumentBase
    {
        private readonly HashSet<T> _held = new(ReferenceEqualityComparer.Instance);

        /// <summary>How many of <see cref="Held"/> are on a page the crawl counts, which a refused one is not.</summary>
        private int _heldOnTakenPages;

        /// <summary>
        ///     The records held back, as the crawl read them. A publish rewrites a record's id, which
        ///     <see cref="RecentRecords{T}.TakesFromCrawl"/> reads, so it is not asked again.
        /// </summary>
        public IReadOnlySet<T> Held => _held;

        public async Task<bool> PublishAsync(T[] page)
        {
            var crawled = new List<T>(page.Length);
            foreach (var record in page)
            {
                if (recent is not null && recent.TakesFromCrawl(record, crawledFrom!.Value))
                    _held.Add(record);
                else
                    crawled.Add(record);
            }

            if (crawled.Count > 0 && !await publishAsync([.. crawled]))
                return false;

            _heldOnTakenPages += page.Length - crawled.Count;
            return true;
        }

        /// <summary><paramref name="outcome"/> counting only what the crawl handed to its publish.</summary>
        public PagedCrawlOutcome Counted(PagedCrawlOutcome outcome) => outcome with { Count = outcome.Count - _heldOnTakenPages };
    }

    /// <summary>
    ///     Runs a crawl that publishes through <paramref name="crawled"/>. When the crawl fails or throws, what it
    ///     held back is published before this returns or rethrows: the crawl's marks have stepped past it, and a
    ///     failure that comes back on every sync would leave it unpublished until no window reads it. After a crawl
    ///     that succeeded the caller publishes it with the rest of the window (<see cref="PublishUncrawledAsync{T}"/>).
    /// </summary>
    private async Task<PagedCrawlOutcome> CrawlHoldingBackAsync<T>(
        RecentRecords<T>? recent,
        CrawledPublish<T> crawled,
        Func<Task<PagedCrawlOutcome>> crawlAsync,
        TConfig config,
        CancellationToken cancellationToken)
        where T : ProcessableDocumentBase
    {
        PagedCrawlOutcome outcome;
        try
        {
            outcome = crawled.Counted(await crawlAsync());
        }
        catch (Exception ex) when (recent is not null && CallerCancellation.IsNot(ex, cancellationToken))
        {
            try
            {
                await PublishUncrawledAsync(recent, crawled.Held, null, config, cancellationToken);
            }
            // Stryker disable once Block : the block only logs
            catch (Exception publishEx) when (CallerCancellation.IsNot(publishEx, cancellationToken))
            {
                // Stryker disable once Statement,String : a log line
                _logger.LogError(publishEx, "Publishing what the crawl held back failed after the crawl did");
            }

            throw;
        }

        if (recent is null || outcome.Success)
            return outcome;

        var held = await PublishUncrawledAsync(recent, crawled.Held, null, config, cancellationToken);
        return outcome with { Count = outcome.Count + held.Count };
    }

    /// <summary>
    ///     This catch-up's reconcile window for <paramref name="family"/>: its full one once
    ///     <see cref="FullReconcileEvery"/> has passed since the last one recorded, otherwise, and for a family with
    ///     no full one, <see cref="RecentReconcileWindow"/> below the crawl's
    ///     resume point. A full window of a collection a crawl has reached starts no later
    ///     than the partial one would, down to <see cref="WideningLimit"/> below <paramref name="now"/>.
    /// </summary>
    private async Task<RecentRecords<T>> RecentRecordsForAsync<T>(
        ReconciledFamily<T> family, DateTime crawlFrom, DateTime now, CancellationToken cancellationToken)
        where T : ProcessableDocumentBase
    {
        var reached = await HasReachMarkAsync(family.Name, cancellationToken);
        var holdsCopies = family.HasCopies && reached && RecentWindowStart(crawlFrom) >= now - WideningLimit;

        if (family.Full is not { } full
            || (await ResumeStampAsync(full.StampKey, cancellationToken) is { } last && last <= now && now - last < FullReconcileEvery))
            return new RecentRecords<T>(RecentWindowStart(crawlFrom), Full: false, family.TimeOf, family.KeysOf)
            {
                Copies = family.HasCopies ? new() : null,
                HoldsCopies = holdsCopies,
            };

        // The window after a sync that held copies back reads no less below its resume point than a partial one, down to
        // WideningLimit (TakesFromCrawl). A first sync has no reach mark, so no window is widened for it.
        var start = now - full.Window;
        if (reached)
            start = TimeBounds.Earlier(start, TimeBounds.Later(RecentWindowStart(crawlFrom), now - WideningLimit));
        return new RecentRecords<T>(start, Full: true, family.TimeOf, family.KeysOf)
        {
            Copies = family.HasCopies ? new() : null,
            HoldsCopies = holdsCopies,
        };
    }

    /// <param name="StampKey">The resume-state key the last full reconcile time is kept under.</param>
    /// <param name="Window">The window a full reconcile covers.</param>
    private sealed record FullReconcile(string StampKey, TimeSpan Window);

    /// <summary>A collection a catch-up reconciles below its crawl, as <see cref="CrawlAndReconcileAsync{T}"/> does.</summary>
    /// <param name="Name">The crawled collection, as <see cref="BaseConnectorService{TConfig}.CrawlAndPublishAsync{T}"/> names it.</param>
    /// <param name="Full">Its hourly full reconcile, or null when it only reconciles what the crawl's read reaches.</param>
    /// <param name="TimeOf">The time the collection is read and crawled on.</param>
    /// <param name="KeysOf">The keys a stored row can be matched to a served record by.</param>
    /// <param name="GoneUpstream">How rows the source no longer holds are found and deleted.</param>
    /// <param name="HasCopies">Whether its reads leave out <see cref="IdentifierCopies"/>.</param>
    private sealed record ReconciledFamily<T>(
        string Name,
        FullReconcile? Full,
        Func<T, DateTime?> TimeOf,
        Func<T, IEnumerable<string?>> KeysOf,
        Func<IConnectorPublisher, GoneUpstream> GoneUpstream,
        bool HasCopies = true)
        where T : ProcessableDocumentBase;

    private ReconciledFamily<Entry> Entries => new(
        "Glucose", new(EntriesFullReconcileKey, EntriesFullReconcileWindow), EntryTime, EntryKeys, EntriesGoneUpstream);

    private ReconciledFamily<Treatment> Treatments => new(
        "Treatments", new(TreatmentsFullReconcileKey, TreatmentsFullReconcileWindow), TreatmentTime, TreatmentKeys,
        TreatmentsGoneUpstream);

    /// <summary>Activity reconciles over the window entries do (<see cref="EntriesFullReconcileWindow"/>).</summary>
    private ReconciledFamily<Activity> Activities => new(
        "Activity", new(ActivityFullReconcileKey, EntriesFullReconcileWindow),
        a => ParseCreatedAt(a.CreatedAt)?.UtcDateTime, a => [a.Id, a.UpstreamIdentifier], ActivityGoneUpstream);

    /// <summary>
    ///     Device statuses have no full reconcile: each is large and one comes every few minutes, so a read further
    ///     back than the crawl's own would download many of them again every hour. An API v3 client gives each an
    ///     <c>identifier</c> of its own, so none is taken for a copy of another.
    /// </summary>
    private ReconciledFamily<DeviceStatus> DeviceStatuses => new(
        "DeviceStatus", Full: null,
        d => ParseCreatedAt(d.CreatedAt)?.UtcDateTime, d => [d.Id, d.UpstreamIdentifier], DeviceStatusesGoneUpstream,
        HasCopies: false);

    /// <summary>
    ///     Crawls one family from <paramref name="crawlFrom"/> and, on an open-ended run, reconciles the
    ///     window <see cref="RecentRecordsForAsync{T}"/> gives below it (<see cref="ReconcileRecentAsync{T}"/>),
    ///     recording a full reconcile that succeeded under the family's stamp. <c>fetchPages</c> reads between
    ///     two bounds, collecting every page into the window's records.
    /// </summary>
    /// <returns>The outcome, and the window's records when one was reconciled.</returns>
    private async Task<(PagedCrawlOutcome Outcome, RecentRecords<T>? Recent)> CrawlAndReconcileAsync<T>(
        ReconciledFamily<T> family,
        DateTime? crawlFrom,
        DateTime? to,
        bool openEnded,
        Func<DateTime?, DateTime?, RecentRecords<T>?, IAsyncEnumerable<T[]>> fetchPages,
        Func<T[], Task<bool>> publishAsync,
        TConfig config,
        CancellationToken cancellationToken)
        where T : ProcessableDocumentBase
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var recent = openEnded && crawlFrom is { } from
            ? await RecentRecordsForAsync(family, from, now, cancellationToken)
            : null;

        var crawled = new CrawledPublish<T>(publishAsync, recent, crawlFrom);
        var outcome = await CrawlHoldingBackAsync(recent, crawled, () => CrawlAndPublishAsync(
            family.Name, crawlFrom, to,
            (pageFrom, pageTo) => fetchPages(pageFrom, pageTo, recent),
            family.TimeOf,
            crawled.PublishAsync,
            config.MaxCount,
            cancellationToken), config, cancellationToken);

        if (recent is null || !outcome.Success)
            return (outcome, recent);

        var reconciled = await ReconcileRecentAsync(
            recent, crawlFrom!.Value, config, crawled.Held, family.GoneUpstream, cancellationToken);
        if (reconciled.Success && recent.Full)
            await SetResumeStampAsync(family.Full!.StampKey, now, cancellationToken);
        return (outcome.Plus(reconciled), recent);
    }

    /// <summary>
    ///     The keys a stored reading is matched to its served entry by: its <c>_id</c>, and the
    ///     <c>identifier</c> that names the reading once write-back moved it, which gives it a new <c>_id</c>.
    /// </summary>
    private static IEnumerable<string?> EntryKeys(Entry entry) => [entry.Id, entry.UpstreamIdentifier];

    private static DateTime? TreatmentTime(Treatment treatment) => ParseCreatedAt(treatment.CreatedAt)?.UtcDateTime;

    /// <summary>
    ///     The keys a stored treatment can be matched to its served document by: its <c>_id</c>, its
    ///     uploader's <c>id</c>, and the <c>identifier</c> write-back gave it, which is where a treatment
    ///     Nocturne wrote back and stores under that key is recognised although the source gave it an
    ///     <c>_id</c> of its own.
    /// </summary>
    private static IEnumerable<string?> TreatmentKeys(Treatment treatment) =>
        [treatment.Id, TreatmentClientId.Of(treatment), treatment.UpstreamIdentifier];

    /// <summary>
    ///     Catches up on what the event-time crawl cannot see, from what the crawl's own read returned in
    ///     the reconcile window (<see cref="PublishUncrawledAsync{T}"/>). Trio edits a treatment by
    ///     deleting and re-uploading it under the original event time, which the crawl misses. It also
    ///     misses an edit made in place under the same id (Loop, AAPS, Careportal), and an entry an
    ///     uploader marks <c>isValid: false</c>. Those are published again, under the recent publish's
    ///     rule (<see cref="ITreatmentPublisher.PublishRecentTreatmentsAsync"/>,
    ///     <see cref="IGlucosePublisher.PublishRecentEntriesAsync"/>,
    ///     <see cref="IMetadataPublisher.PublishRecentActivityAsync"/>,
    ///     <see cref="IDevicePublisher.PublishRecentDeviceStatusAsync"/>). Nightscout's v1 API hard-deletes and
    ///     leaves no tombstone to page for. Stored rows the read did not return are therefore deleted
    ///     once the source confirms them gone (<see cref="DeleteGoneUpstreamAsync"/>), after which other documents
    ///     of the same doses are published again (<see cref="OtherDocuments"/>), and one it holds
    ///     at another time is published at that time (<see cref="FoundUpstream{T}"/>).
    /// </summary>
    /// <param name="crawledFrom">The crawl's own lower bound; it already published what lies above.</param>
    /// <param name="held">What the crawl held back (<see cref="CrawledPublish{T}.Held"/>).</param>
    /// <returns>How many records were written, not how many were compared.</returns>
    private async Task<PagedCrawlOutcome> ReconcileRecentAsync<T>(
        RecentRecords<T> recent, DateTime crawledFrom, TConfig config,
        IReadOnlySet<T> held,
        Func<IConnectorPublisher, GoneUpstream> goneUpstream, CancellationToken cancellationToken)
        where T : ProcessableDocumentBase
    {
        if (Publisher is not { IsAvailable: true } publisher || recent.Records.Count == 0)
            return new PagedCrawlOutcome(0, true);

        var republished = await PublishUncrawledAsync(recent, held, crawledFrom, config, cancellationToken);
        if (!republished.Success)
            return republished;

        var known = recent is RecentRecords<Treatment> ? await KnownKeptDosesAsync(cancellationToken) : [];
        var kept = recent is RecentRecords<Treatment> treatments
            ? await KeptDosesAsync(publisher, treatments, known, crawledFrom, cancellationToken)
            : [];

        // Not a publish: the delete pass reads and removes stored rows, which no route covers.
        var source = goneUpstream(publisher);
        var stillHeld = new HashSet<string>(StringComparer.Ordinal);
        var gone = await DeleteGoneUpstreamAsync(
            source, recent.WindowStart, recent.Served, recent.Unreadable, kept, stillHeld, recent.Full, cancellationToken)
            ?? new HashSet<string>();

        string[] named = [.. stillHeld, .. kept.Where(k => stillHeld.Contains(k.Id)).Select(k => k.SourceId)];
        var found = FoundUpstream(source, named, recent);
        Treatment[] foundTreatments = [.. found.OfType<Treatment>()];
        // Both read the source's ids, which the publish rewrites.
        CountUnreadDoses([.. foundTreatments.Where(t => t.UnreadDoses != UnreadDoses.None)], "FollowMovedTreatments");
        var readable = foundTreatments.Where(t => t.UnreadDoses == UnreadDoses.None)
            .Select(t => LegacyIdCase.Stored(t.Id)!).ToHashSet(StringComparer.Ordinal);
        foreach (var treatment in foundTreatments.Where(t => t.UnreadDoses == UnreadDoses.None && t.Id is not null))
            Unread.AddRead(UnreadKeyOf<Treatment>(treatment.Id!));
        var followed = await PublishRecentAsync(found, config, cancellationToken);
        var left = recent is RecentRecords<Treatment> read
            ? await PublishRecentAsync(OtherDocuments(read, deleted: gone.Count > 0), config, cancellationToken)
            : new PagedCrawlOutcome(0, true);
        if (followed.Success)
        {
            var until = Clock.GetUtcNow().UtcDateTime + LookUpAgainAfter;
            foreach (var id in stillHeld)
                _lookups.Remember(LookupSource, id, until);
        }

        await RecordKeptDosesAsync(
            known,
            [.. kept.Where(k => !gone.Contains(k.Id)
                && !(followed.Success && readable.Contains(LegacyIdCase.Stored(k.SourceId)!)))],
            cancellationToken);
        return republished.Plus(followed).Plus(left) with { Success = followed.Success && left.Success };
    }

    /// <summary>What <see cref="DeleteGoneUpstreamAsync"/> reads, looks up and deletes for one collection.</summary>
    /// <param name="Collection">The collection, for logging.</param>
    /// <param name="StoredAsync">The ids this connector stored in a window, each with its stored time.</param>
    /// <param name="CanLookUp">Whether the source can be asked for an id by itself.</param>
    /// <param name="ExistsAsync">Whether the source still holds an id, looked up near its stored time.</param>
    /// <param name="DeleteAsync">Deletes this connector's rows under the ids, returning how many.</param>
    /// <param name="FoundAroundAsync">
    ///     Whether a read of the range around a stored time finds an id <paramref name="ExistsAsync"/>
    ///     did not, for a document no find by id can reach.
    /// </param>
    /// <param name="FindAtAnyDateAsync">
    ///     Adds to the set each of the ids the source may still hold at another time, by the keys
    ///     <paramref name="ExistsAsync"/> does not search every date for.
    /// </param>
    /// <param name="FindOnceAsync">The readable documents a path of the collection serves, asked for with one attempt.</param>
    private sealed record GoneUpstream(
        string Collection,
        Func<DateTime, DateTime, CancellationToken, Task<IReadOnlyDictionary<string, DateTime>>> StoredAsync,
        Func<string, bool> CanLookUp,
        Func<string, DateTime, CancellationToken, Task<bool>> ExistsAsync,
        Func<IReadOnlySet<string>, CancellationToken, Task<int>> DeleteAsync,
        Func<string, DateTime, CancellationToken, Task<bool>> FoundAroundAsync,
        Func<IReadOnlyCollection<string>, ISet<string>, CancellationToken, Task> FindAtAnyDateAsync,
        Func<string, CancellationToken, Task<IReadOnlyList<ProcessableDocumentBase>>> FindOnceAsync)
    {
        /// <summary>
        ///     The documents the lookups served, those of a canary and of a source that ignored the find among them
        ///     (<see cref="FoundUpstream{T}"/>).
        /// </summary>
        public required List<ProcessableDocumentBase> Found { get; init; }

        /// <summary>
        ///     Each the path of a find, at any date, of a list of ids by a field other than <c>_id</c>, given the most
        ///     documents to serve, for <see cref="FindMovedAsync"/>. None of these fields is indexed, so a find can read
        ///     the whole collection. A search sends no more of them than the delete pass sends for the few missing
        ///     (<see cref="FindAtAnyDateAsync{T}"/>), in the same limit of time. Device statuses have none (<see cref="DeviceStatusesGoneUpstream"/>).
        /// </summary>
        public IReadOnlyList<Func<string[], int, string>> ClientKeyFinds { get; init; } = [];
    }

    /// <summary>Adds what a lookup served to <paramref name="found"/>.</summary>
    /// <returns>Whether it served anything, readable or not.</returns>
    private static bool TakeFound<T>(Served<T> served, List<ProcessableDocumentBase> found)
        where T : ProcessableDocumentBase
    {
        found.AddRange(served.Documents);
        return served.Any;
    }

    private GoneUpstream TreatmentsGoneUpstream(IConnectorPublisher publisher)
    {
        var found = new List<ProcessableDocumentBase>();
        return new GoneUpstream(
            "treatments",
            (from, to, ct) => publisher.Treatments.GetStoredTreatmentIdsAsync(ConnectorSource, from, to, ct),
            _ => true,
            async (id, at, ct) => TakeFound(await FindTreatmentUpstreamAsync(id, at, ct), found),
            (ids, ct) => publisher.Treatments.DeleteTreatmentsAsync(ConnectorSource, ids, ct),
            async (id, at, ct) =>
            {
                var (copies, mayHold) = await ReadAroundAsync(id, at, ct);
                found.AddRange(copies);
                return copies.Count > 0 || mayHold;
            },
            (ids, held, ct) => FindTreatmentsAtAnyDateAsync(ids, found, held, ct),
            FindOnceAsync<Treatment>)
        {
            Found = found,
            ClientKeyFinds =
            [
                (ids, count) => BuildCreatedAtUrl("treatments", DateTime.UnixEpoch, null, count)
                    + FindAny("id", [.. ids.SelectMany(LegacyIdCase.UpstreamForms)]),
                (ids, count) => BuildCreatedAtUrl("treatments", DateTime.UnixEpoch, null, count) + FindIdentifiers(ids),
            ],
        };
    }

    /// <remarks>
    ///     Only an ObjectId can be asked for: a <c>find[_id]</c> of any other value is an error on releases
    ///     that cast it to an ObjectId.
    /// </remarks>
    private GoneUpstream EntriesGoneUpstream(IConnectorPublisher publisher)
    {
        var found = new List<ProcessableDocumentBase>();
        return new GoneUpstream(
            "entries",
            (from, to, ct) => publisher.Glucose.GetStoredEntryIdsAsync(ConnectorSource, from, to, ct),
            MongoObjectId.IsObjectIdAnyCase,
            (id, at, ct) => EntryExistsUpstreamAsync(id, at, found, ct),
            (ids, ct) => publisher.Glucose.DeleteEntriesAsync(ConnectorSource, ids, ct),
            (id, at, ct) => EntryFoundAroundAsync(id, at, found, ct),
            (ids, held, ct) => FindEntriesAtAnyDateAsync(ids, found, held, ct),
            FindOnceAsync<Entry>)
        {
            Found = found,
            ClientKeyFinds = [(ids, count) => BuildEntriesUrl(DateTime.UnixEpoch, null, count) + FindIdentifiers(ids)],
        };
    }

    /// <remarks>Only an ObjectId can be asked for, as for <see cref="EntriesGoneUpstream"/>.</remarks>
    private GoneUpstream ActivityGoneUpstream(IConnectorPublisher publisher)
    {
        var found = new List<ProcessableDocumentBase>();
        return new GoneUpstream(
            "activity",
            (from, to, ct) => publisher.Metadata.GetStoredActivityIdsAsync(ConnectorSource, from, to, ct),
            MongoObjectId.IsObjectIdAnyCase,
            (id, _, ct) => ActivityExistsUpstreamAsync(id, found, ct),
            (ids, ct) => publisher.Metadata.DeleteActivityAsync(ConnectorSource, ids, ct),
            (id, at, ct) => ActivityFoundAroundAsync(id, at, found, ct),
            (ids, held, ct) => FindActivitiesAtAnyDateAsync(ids, found, held, ct),
            FindOnceAsync<Activity>)
        {
            Found = found,
            ClientKeyFinds =
                [(ids, count) => BuildCreatedAtUrl("activity", DateTime.UnixEpoch, null, count) + FindIdentifiers(ids)],
        };
    }

    /// <remarks>
    ///     Only an ObjectId can be asked for, as for <see cref="EntriesGoneUpstream"/>. The <c>identifier</c> is asked for
    ///     near the stored time alone, also when many are missing: it is not indexed, and this is the largest collection
    ///     of a site. A status is held under it alone only once write-back sent an edit of it, or an uploader copied it,
    ///     so of many that moved few are. Such a one keeps its row at the old time.
    /// </remarks>
    private GoneUpstream DeviceStatusesGoneUpstream(IConnectorPublisher publisher)
    {
        const string collection = "devicestatus";
        var found = new List<ProcessableDocumentBase>();
        return new GoneUpstream(
            collection,
            (from, to, ct) => publisher.Device.GetStoredDeviceStatusIdsAsync(ConnectorSource, from, to, ct),
            MongoObjectId.IsObjectIdAnyCase,
            async (id, at, ct) =>
                TakeFound(await FetchDocumentsAsync<DeviceStatus>(
                    $"/api/v1/{collection}.json?count=1&find[_id]={Uri.EscapeDataString(id)}", "LookUpDeviceStatus", ct), found)
                || TakeFound(await FetchDocumentsAsync<DeviceStatus>(
                    BuildCreatedAtUrl(collection, at - LookupReach, at + LookupReach, 1)
                    + $"&find[identifier]={Uri.EscapeDataString(id)}", "LookUpDeviceStatus", ct), found),
            (ids, ct) => publisher.Device.DeleteDeviceStatusesAsync(ConnectorSource, ids, ct),
            async (id, at, ct) =>
            {
                var unreadable = new UnreadableAround();
                await foreach (var page in FetchCreatedAtPagesAsync<DeviceStatus>(
                    at - ReconcileReadMargin, at + ReconcileReadMargin, collection, d => d.CreatedAt,
                    "ConfirmDeviceStatusGone", ct, unreadable.Take))
                    found.AddRange(page.Where(d => NamesInAnyCase(d, id)));

                return found.Any(d => NamesInAnyCase(d, id)) || unreadable.MayHold(id);
            },
            (ids, held, ct) => FindAtAnyDateAsync<DeviceStatus>(ids, found, held, CutOff, ct,
                (asked, limited) => FindByStringIdAsync<DeviceStatus>(collection, asked, limited, maxAttempts: 1)),
            FindOnceAsync<DeviceStatus>)
        {
            Found = found,
        };
    }

    /// <summary>
    ///     Looks an activity up by its <c>_id</c>, then by the <c>identifier</c> write-back gave it. A
    ///     stored activity's time can come from its <c>timestamp</c> rather than its <c>created_at</c>, so
    ///     no created_at range around it is sure to hold it; a find by <c>_id</c> is indexed and skips
    ///     Nightscout's default date window.
    /// </summary>
    private async Task<bool> ActivityExistsUpstreamAsync(
        string id, List<ProcessableDocumentBase> found, CancellationToken cancellationToken)
    {
        const string operation = "LookUpActivity";
        var value = Uri.EscapeDataString(id);
        return TakeFound(await FetchDocumentsAsync<Activity>(
                   $"/api/v1/activity.json?count=1&find[_id]={value}", operation, cancellationToken), found)
               || TakeFound(await FetchDocumentsAsync<Activity>(
                   BuildCreatedAtUrl("activity", DateTime.UnixEpoch, null, 1) + $"&find[identifier]={value}", operation, cancellationToken), found);
    }

    /// <summary>
    ///     Whether the activities with a <c>created_at</c> from <see cref="ReconcileReadMargin"/> before
    ///     <paramref name="at"/> on include <paramref name="id"/> in either case. Releases before
    ///     15.0.9 cast a 24-hex <c>find[_id]</c> to an ObjectId, and keep a posted string <c>_id</c>, so that
    ///     find does not reach it. The stored time can be the activity's <c>timestamp</c>, which no query can
    ///     search, so the read is bounded by the <c>created_at</c> an upload gets at or after that time.
    ///     No release before 15.0.9 sets <c>created_at</c> on a POST that sends one: 15.0.3 to 15.0.6 set
    ///     it only on a PUT, and 15.0.7 and 15.0.8 only when the client sends none.
    /// </summary>
    /// <remarks>
    ///     An activity sent to 15.0.3 to 15.0.8 with a 24-hex string <c>_id</c> and its own
    ///     <c>created_at</c> more than <see cref="ReconcileReadMargin"/> before its <c>timestamp</c> is
    ///     outside the read. The search of every date finds it (<see cref="FindByStringIdAsync{T}"/>).
    /// </remarks>
    private async Task<bool> ActivityFoundAroundAsync(
        string id, DateTime at, List<ProcessableDocumentBase> found, CancellationToken cancellationToken)
    {
        var unreadable = new UnreadableAround();
        await foreach (var page in FetchCreatedAtPagesAsync<Activity>(
            at - ReconcileReadMargin, null, "activity", a => a.CreatedAt,
            "ConfirmActivityGone", cancellationToken, unreadable.Take))
        {
            if (page.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) is { } activity)
            {
                found.Add(activity);
                return true;
            }
        }

        return unreadable.MayHold(id);
    }

    /// <summary>
    ///     Deletes this connector's stored rows from <paramref name="windowStart"/> on that
    ///     <paramref name="read"/> lacks, once a lookup by id, the read around its time
    ///     (<see cref="GoneUpstream.FoundAroundAsync"/>) and the search of every date
    ///     (<see cref="GoneUpstream.FindAtAnyDateAsync"/>) find each one gone. The read alone
    ///     proves nothing: the crawl can step past a crowded millisecond, and a stored time
    ///     can differ from its created_at. The lookup is trusted only once it finds a record the
    ///     read did return, so a source that cannot answer it deletes nothing. A failed lookup also
    ///     deletes nothing and leaves the sync's result alone, also one that was cut off
    ///     (<see cref="FindAtAnyDateAsync{T}"/>), as does more missing than
    ///     <see cref="MaxLookupsPerSync"/> or <see cref="FewMissing"/> allow. So many missing are only searched for as
    ///     moved (<see cref="FindMovedAsync"/>), which deletes nothing. A failed lookup of a row in
    ///     <paramref name="kept"/> keeps only that row, so one that fails each time does not stop the others.
    /// </summary>
    /// <param name="read">
    ///     The keys the read returned, each with its time, as <see cref="RecentRecords{T}.Served"/> holds them.
    /// </param>
    /// <param name="unreadable">The keys the read returned on documents it could not read (<see cref="RecentRecords{T}.Unreadable"/>).</param>
    /// <param name="kept">
    ///     The rows that keep an unread dose, whose document can be far from them in time. Each is gone only once
    ///     <see cref="KeptDocumentHeldAsync"/> does not find its document either. One stored before the window is
    ///     looked up as well while its document's last known time is in the window. They count towards
    ///     <see cref="KeptDoseLookupsPerSync"/> and not towards the limits on missing records.
    /// </param>
    /// <param name="held">Takes the ids a lookup did not find gone, also when a later lookup fails.</param>
    /// <param name="full">Whether this is the full reconcile (<see cref="RecentRecords{T}.Full"/>).</param>
    /// <param name="cancellationToken">Cancels the lookups.</param>
    /// <param name="until">The latest stored time to judge, or null for now.</param>
    /// <returns>
    /// The ids confirmed gone, whose rows are deleted, or null when a lookup failed or, with <paramref name="until"/>, one
    /// that was cut off before is not tried again yet.
    /// </returns>
    private async Task<IReadOnlySet<string>?> DeleteGoneUpstreamAsync(
        GoneUpstream gone,
        DateTime windowStart,
        IReadOnlyDictionary<string, DateTime> read,
        IReadOnlySet<string> unreadable,
        IReadOnlyList<KeptDose> kept,
        ISet<string> held,
        bool full,
        CancellationToken cancellationToken,
        DateTime? until = null)
    {
        var none = new HashSet<string>();
        var now = Clock.GetUtcNow().UtcDateTime;
        bool Missing(string id) =>
            !read.ContainsKey(id) && !unreadable.Contains(id) && gone.CanLookUp(id)
            && !LookedUpRecently(id, now) && !LookedUpRecently(CutOff(id), now);

        var stored = await gone.StoredAsync(windowStart, until ?? now, cancellationToken);
        if (until is not null && stored.Keys.Any(id => !read.ContainsKey(id) && !unreadable.Contains(id) && LookedUpRecently(CutOff(id), now)))
            return null;
        var missingKept = kept
            .Where(k => Missing(k.Id) && Missing(LegacyIdCase.Stored(k.SourceId)!)
                && (stored.ContainsKey(k.Id) || k.DocumentAt >= windowStart))
            .ToDictionary(k => k.Id, StringComparer.Ordinal);
        var candidates = stored
            .Where(s => Missing(s.Key) && !missingKept.ContainsKey(s.Key))
            .Select(s => (Id: s.Key, At: s.Value))
            .ToList();

        if (candidates.Count == 0 && missingKept.Count == 0)
            return none;

        var judged = stored.Count - missingKept.Keys.Count(stored.ContainsKey);
        if (candidates.Count > MaxLookupsPerSync || (candidates.Count > FewMissing && candidates.Count * 5 > judged))
        {
            _logger.LogWarning(
                "[{ConnectorSource}] {Missing} of {Stored} stored {Collection} since {Since:u} are missing from the source; deleting none",
                ConnectorSource, candidates.Count, judged, gone.Collection, windowStart);
            await FindMovedAsync(gone, candidates, held, full, cancellationToken);
            return none;
        }

        var present = read.Where(r => gone.CanLookUp(r.Key)).Select(r => (Id: r.Key, At: r.Value)).ToList();
        var asked = await KeptDosesToLookUpAsync(
            [.. kept.Where(k => missingKept.ContainsKey(k.Id))], present, cancellationToken);
        candidates.AddRange(asked.Select(k => (k.Id, stored.TryGetValue(k.Id, out var at) ? at : k.DocumentAt)));
        if (missingKept.Count > KeptDoseLookupsPerSync)
        {
            _logger.LogWarning(
                "[{ConnectorSource}] {Missing} stored {Collection} with a dose kept for an unread one are missing from the source; looking {Asked} up and keeping {Left} until a later sync",
                ConnectorSource, missingKept.Count, gone.Collection, asked.Count, missingKept.Count - asked.Count);
        }

        var goneIds = await ConfirmGoneByShapeAsync(
            gone.Collection,
            candidates,
            present,
            gone.ExistsAsync,
            async (id, at, ct) =>
            {
                try
                {
                    if (!await gone.ExistsAsync(id, at, ct)
                        && !(missingKept.TryGetValue(id, out var dose) && await KeptDocumentHeldAsync(gone, dose, ct))
                        && !await gone.FoundAroundAsync(id, at, ct))
                        return false;
                }
                catch (Exception ex) when (missingKept.ContainsKey(id) && ConnectorFaults.IsSourceFailure(ex, ct))
                {
                    _logger.LogWarning(ex,
                        "[{ConnectorSource}] Looking one of the stored {Collection} with a kept dose up by id failed; keeping it until a later sync",
                        ConnectorSource, gone.Collection);
                    return true;
                }

                held.Add(id);
                return true;
            },
            cancellationToken,
            async (ids, ct) =>
            {
                // A kept dose's document was asked for at any date above, where a failure costs only that dose.
                string[] asked = [.. ids.Where(id => !missingKept.ContainsKey(id))];
                if (asked.Length > 0)
                    await gone.FindAtAnyDateAsync(asked, held, ct);

                return held;
            });

        if (goneIds is null)
            return null;
        if (goneIds.Count == 0)
            return none;

        var deleted = await gone.DeleteAsync(goneIds, cancellationToken);
        _logger.LogInformation(
            "[{ConnectorSource}] Deleted {Records} records of {Missing} {Collection} the source no longer has",
            ConnectorSource, deleted, goneIds.Count, gone.Collection);
        return goneIds;
    }

    /// <summary>
    ///     The ids of <paramref name="missing"/> the source is confirmed to have lost, for a source whose
    ///     lookup by id cannot be trusted alone. Misses are grouped by id shape, and a group is
    ///     looked up only once a canary of its shape, taken from <paramref name="present"/>, is found by
    ///     <paramref name="canaryExistsAsync"/>. A canary not found means the lookup cannot answer, so none is
    ///     gone and the result is empty. A shape with no canary is skipped.
    /// </summary>
    /// <param name="collection">The collection, for logging.</param>
    /// <param name="missing">Each id the read did not return, with its stored time.</param>
    /// <param name="present">Ids the source is known to hold, each with its time, in the order a canary is taken.</param>
    /// <param name="canaryExistsAsync">Whether the source finds a canary by id.</param>
    /// <param name="foundAsync">Whether the source still holds an id; the id is not gone when true.</param>
    /// <param name="heldAsync">A last search for all the ids <paramref name="foundAsync"/> did not find, giving those that are not gone.</param>
    /// <returns>The gone ids, or null when a lookup failed and nothing is known.</returns>
    private async Task<HashSet<string>?> ConfirmGoneByShapeAsync(
        string collection,
        IEnumerable<(string Id, DateTime At)> missing,
        IEnumerable<(string Id, DateTime At)> present,
        Func<string, DateTime, CancellationToken, Task<bool>> canaryExistsAsync,
        Func<string, DateTime, CancellationToken, Task<bool>> foundAsync,
        CancellationToken cancellationToken,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IEnumerable<string>>>? heldAsync = null)
    {
        var goneIds = new HashSet<string>(StringComparer.Ordinal);
        var known = present.ToList();
        try
        {
            foreach (var kind in missing.GroupBy(m => MongoObjectId.IsObjectIdAnyCase(m.Id)))
            {
                if (known.FirstOrDefault(p => MongoObjectId.IsObjectIdAnyCase(p.Id) == kind.Key) is not { Id: not null } canary)
                    continue;

                if (!await canaryExistsAsync(canary.Id, canary.At, cancellationToken))
                {
                    _logger.LogWarning(
                        "[{ConnectorSource}] The source could not find one of its {Collection} it holds by id; deleting none",
                        ConnectorSource, collection);
                    return [];
                }

                foreach (var (id, at) in kind)
                {
                    if (!await foundAsync(id, at, cancellationToken))
                        goneIds.Add(id);
                }
            }

            if (heldAsync is not null && goneIds.Count > 0)
                goneIds.ExceptWith(await heldAsync([.. goneIds], cancellationToken));
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            _logger.LogWarning(ex,
                "[{ConnectorSource}] Looking {Collection} up by id failed; deleting none", ConnectorSource, collection);
            return null;
        }

        return goneIds;
    }

    /// <summary>
    ///     Looks an entry up by its <c>_id</c> at whatever time, then by its <c>identifier</c>
    ///     (<see cref="EntryKeys"/>) within <see cref="ReconcileReadMargin"/> of its stored time. The find by <c>_id</c>
    ///     names no <c>date</c>: it is indexed, skips Nightscout's default date window, and so also serves an entry
    ///     whose <c>date</c> no bound matches.
    /// </summary>
    private async Task<bool> EntryExistsUpstreamAsync(
        string id, DateTime at, List<ProcessableDocumentBase> found, CancellationToken cancellationToken)
    {
        const string operation = "LookUpEntry";
        var value = Uri.EscapeDataString(id);
        return TakeFound(await FetchDocumentsAsync<Entry>(
                   $"/api/v1/entries.json?count=1&find[_id]={value}", operation, cancellationToken), found)
               || TakeFound(await FetchDocumentsAsync<Entry>(
                   BuildEntriesUrl(at - ReconcileReadMargin, at + ReconcileReadMargin, 1) + $"&find[identifier]={value}",
                   operation, cancellationToken), found);
    }

    /// <summary>
    ///     Whether the entries dated within <see cref="ReconcileReadMargin"/> of <paramref name="at"/>
    ///     include <paramref name="id"/>. 15.0.7 and 15.0.8 cast a 24-hex <c>find[_id]</c> to an ObjectId,
    ///     so they cannot find an entry an older release stored under a string <c>_id</c>. A full page, or a
    ///     document that cannot be read, cannot rule the id out, so it counts as found.
    /// </summary>
    private async Task<bool> EntryFoundAroundAsync(
        string id, DateTime at, List<ProcessableDocumentBase> found, CancellationToken cancellationToken)
    {
        const string operation = "ConfirmEntryGone";
        var count = _currentConfig.MaxCount;
        var around = await FetchDocumentsAsync<Entry>(
            BuildEntriesUrl(at - ReconcileReadMargin, at + ReconcileReadMargin, count), operation, cancellationToken);

        Entry[] named = [.. around.Documents.Where(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))];
        found.AddRange(named);
        return named.Length > 0
            || around.Count >= count
            || around.Unreadable.Any(d => MayBe(d, id));
    }

    private RecordLookupSource LookupSource => new(_tenant.TenantId, ServiceName, _address?.Base ?? string.Empty);

    /// <summary>
    ///     What an id is remembered as when only the finds of the delete pass for it were cut off. It is a key of its own,
    ///     so that <see cref="RecheckOpenSpansAsync"/> still reads an open span again.
    /// </summary>
    private static string CutOff(string id) => "cut off:" + id;

    /// <summary>As <see cref="CutOff"/>, for an open span whose find at any date was cut off in the recheck.</summary>
    private static string RecheckCutOff(string id) => "recheck cut off:" + id;

    private bool LookedUpRecently(string id, DateTime now) => _lookups.LookedUpRecently(LookupSource, id, now);

    /// <summary>
    ///     Looks a treatment up by the field its id came from. A treatment is read under its <c>_id</c>,
    ///     but a row can still be stored under an uploader's own <c>id</c> (Trio's UUID) if no read has
    ///     moved it since (<see cref="ITreatmentPublisher.PublishTreatmentsAsync"/>). An id that is not
    ///     an ObjectId is therefore looked up by <c>id</c>. Asking for it by <c>_id</c> is an error on
    ///     Nightscout releases that cast the value to an ObjectId. An ObjectId-shaped id is looked up by
    ///     <c>_id</c> and then by <c>id</c>. Either is then looked up by <c>identifier</c>, where
    ///     write-back put the key of a treatment Nocturne stores under it (see
    ///     <see cref="TreatmentKeys"/>), in one query: as it is, and as
    ///     <see cref="MongoObjectId.Coerce"/> of it, the uuid prefix or hash write-back has created under
    ///     since. A row relabelled to the connector still holds the key it was stored under before. Neither
    ///     <c>id</c> nor <c>identifier</c> is indexed, so a lookup by them is bounded to the
    ///     created_at range the treatment can sit in: <paramref name="at"/>, give or take
    ///     <see cref="BackwardTimePager.CreatedAtOffsetEnvelope"/> and <see cref="ReconcileReadMargin"/>.
    /// </summary>
    private async Task<bool> TreatmentExistsUpstreamAsync(string id, DateTime at, CancellationToken cancellationToken) =>
        (await FindTreatmentUpstreamAsync(id, at, cancellationToken)).Any;

    /// <summary>
    ///     The documents <see cref="TreatmentExistsUpstreamAsync"/> finds: those of the first field that
    ///     names <paramref name="id"/>, or none.
    /// </summary>
    private async Task<Served<Treatment>> FindTreatmentUpstreamAsync(string id, DateTime at, CancellationToken cancellationToken) =>
        MongoObjectId.IsObjectIdAnyCase(id) && await FindTreatmentByObjectIdAsync(id, cancellationToken) is { Any: true } byId
            ? byId
            : await FindTreatmentByClientKeysAsync(id, at, cancellationToken);

    /// <summary>
    ///     The document <c>find[_id]</c> finds for an ObjectId-shaped <paramref name="id"/>, at whatever time: the find
    ///     is indexed and skips Nightscout's default date window.
    /// </summary>
    private Task<Served<Treatment>> FindTreatmentByObjectIdAsync(string id, CancellationToken cancellationToken) =>
        FetchDocumentsAsync<Treatment>(
            $"/api/v1/treatments.json?count=1&find[_id]={Uri.EscapeDataString(id)}", "LookUpTreatment", cancellationToken);

    /// <summary>The documents found by <c>id</c>, else by <c>identifier</c>, as <see cref="TreatmentExistsUpstreamAsync"/> looks.</summary>
    private async Task<Served<Treatment>> FindTreatmentByClientKeysAsync(string id, DateTime at, CancellationToken cancellationToken)
    {
        if (await LookUpTreatmentAsync(at, FindAny("id", LegacyIdCase.UpstreamForms(id)), cancellationToken) is { Any: true } byClientId)
            return byClientId;

        return await LookUpTreatmentAsync(at, FindIdentifiers([id]), cancellationToken);
    }

    /// <summary>A find by <c>identifier</c> for every value write-back can have sent for one of <paramref name="ids"/>.</summary>
    private static string FindIdentifiers(IEnumerable<string> ids) =>
        FindIn("identifier", ids
            .SelectMany(id => LegacyIdCase.UpstreamForms(id).Append(MongoObjectId.Coerce(id)!))
            .Distinct(StringComparer.Ordinal));

    /// <summary>A find by <paramref name="field"/> for any of <paramref name="values"/>, as an equality when there is one.</summary>
    private static string FindAny(string field, IReadOnlyList<string> values) =>
        values.Count == 1
            ? $"&find[{field}]={Uri.EscapeDataString(values[0])}"
            : FindIn(field, values);

    private static string FindIn(string field, IEnumerable<string> values) =>
        string.Concat(values.Select((value, i) => $"&find[{field}][$in][{i}]={Uri.EscapeDataString(value)}"));

    /// <summary>How far either side of a stored time the <c>created_at</c> of its document can be.</summary>
    private static readonly TimeSpan LookupReach = BackwardTimePager.CreatedAtOffsetEnvelope + ReconcileReadMargin;

    private Task<Served<Treatment>> LookUpTreatmentAsync(DateTime at, string find, CancellationToken cancellationToken)
    {
        var url = BuildCreatedAtUrl("treatments", at - LookupReach, at + LookupReach) + find;

        return FetchDocumentsAsync<Treatment>(url, "LookUpTreatment", cancellationToken);
    }

    /// <summary>
    ///     The site's profile documents: every one when <paramref name="wholeHistory"/>, else the
    ///     newest few. <c>null</c> when the site has no profile route. <c>Cut</c> says that older ones could not be read.
    /// </summary>
    private async Task<(IReadOnlyList<Profile>? Profiles, bool Cut)> FetchProfilesAsync(bool wholeHistory, CancellationToken cancellationToken)
    {
        const string operation = "FetchProfiles";
        var history = wholeHistory
            ? await NightscoutProfileHistory.ReadAllAsync(
                (path, ct) => path == NightscoutProfileHistory.UnpagedPath
                    ? FetchCollectionAsync(path, operation, ct)
                    : FetchProfilePageAsync(path, ct),
                cancellationToken,
                cutAt: count => _logger.LogWarning(
                    "[{ConnectorSource}] Read the newest {Count} profile documents and left out the older ones",
                    ConnectorSource, count))
            : await FetchCollectionAsync(NightscoutProfileHistory.LatestPath, operation, cancellationToken) is { } latest
                ? new NightscoutProfileHistory.History(latest)
                : null;
        if (history?.Cut is { } cut)
        {
            if (!ConnectorFaults.IsSourceFailure(cut, cancellationToken))
                ExceptionDispatchInfo.Throw(cut);
            _logger.LogWarning(cut,
                "[{ConnectorSource}] The profile history could not be read to its end; storing what was read and reading it again later",
                ConnectorSource);
        }

        var profiles = history is null ? null : ReadPublished(history.Documents, operation, new NightscoutDocumentReader<Profile>());

        _logger.LogInformation(
            "[{ConnectorSource}] Retrieved {Count} profiles from Nightscout ({Read})",
            ConnectorSource,
            profiles?.Length ?? 0,
            wholeHistory ? "whole history" : "newest");

        return (profiles, history?.Cut is not null);
    }

    /// <summary>
    ///     One page of profile documents, or <c>null</c> when the site has no such route or the read failed,
    ///     which <see cref="NightscoutProfileHistory.ReadAllAsync"/> answers with the unpaged route.
    /// </summary>
    private Task<JsonElement[]?> FetchProfilePageAsync(string path, CancellationToken cancellationToken) =>
        ExecuteWithRetryAsync<JsonElement[]?>(
            async () =>
            {
                try
                {
                    return await FetchDataCoreAsync<JsonElement[]>("/" + path, cancellationToken) ?? [];
                }
                catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex) && ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return null;
                }
            },
            maxRetries: _currentConfig.MaxRetryAttempts,
            operationName: "FetchProfiles",
            cancellationToken: cancellationToken);

    /// <summary>
    ///     A collection read in one request, or <c>null</c> when the site has no such route: it answers 404.
    ///     Any other failure throws (<see cref="BaseConnectorService{TConfig}.FetchFailed"/>).
    /// </summary>
    private async Task<JsonElement[]?> FetchCollectionAsync(
        string path, string operation, CancellationToken cancellationToken)
    {
        var noRoute = false;
        var documents = await ExecuteWithRetryAsync<JsonElement[]>(
            async () =>
            {
                try
                {
                    return await FetchDataCoreAsync<JsonElement[]>("/" + path, cancellationToken) ?? [];
                }
                catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex) && ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    noRoute = true;
                    return [];
                }
            },
            maxRetries: _currentConfig.MaxRetryAttempts,
            operationName: operation,
            cancellationToken: cancellationToken);

        return documents is null ? throw FetchFailed(operation) : noRoute ? null : documents;
    }

    private async Task<IEnumerable<Food>> FetchFoodAsync(CancellationToken cancellationToken)
    {
        const string operation = "FetchFood";
        var documents = await FetchCollectionAsync(
            $"api/v1/food.json?count={_currentConfig.MaxCount}", operation, cancellationToken);

        if (documents == null || documents.Length == 0)
        {
            _logger.LogInformation(
                "[{ConnectorSource}] No food records found on Nightscout instance",
                ConnectorSource);
            return [];
        }

        var foods = ReadPublished(documents, operation, new NightscoutDocumentReader<Food>());
        foreach (var food in foods)
            food.AsWholeDocument();

        _logger.LogInformation(
            "[{ConnectorSource}] Retrieved {Count} food records from Nightscout",
            ConnectorSource,
            foods.Length);

        return foods;
    }

    /// <summary>The documents of a collection read whole, its unreadable ones counted as a crawl counts them.</summary>
    private T[] ReadPublished<T>(IReadOnlyList<JsonElement> documents, string operation, NightscoutDocumentReader<T> reader)
        where T : class
    {
        var served = ReadServed(documents, operation, reader);
        CountUnreadable(served, operation);
        return served.Documents;
    }

    private async Task<T?> FetchDataAsync<T>(
        string url, string operationName, CancellationToken cancellationToken, int? maxAttempts = null) where T : class
    {
        return await ExecuteWithRetryAsync(
            async () => await FetchDataCoreAsync<T>(url, cancellationToken),
            maxRetries: maxAttempts ?? _currentConfig.MaxRetryAttempts,
            operationName: operationName,
            cancellationToken: cancellationToken);
    }

    private async Task<T?> FetchDataCoreAsync<T>(string url, CancellationToken cancellationToken) where T : class
    {
        var headers = GetAuthHeaders();
        var absoluteUrl = _address?.For(url) ?? url;
        var response = await GetWithHeadersAsync(absoluteUrl, headers, cancellationToken);

        await response.EnsureSuccessWithBodyAsync(cancellationToken);

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(body, UpstreamIdentityJson.ReadOptions, cancellationToken);
    }

    private string BuildEntriesUrl(DateTime? from, DateTime? to, int count)
    {
        var url = $"/api/v1/entries.json?count={count}";

        if (from.HasValue)
        {
            var fromMs = from.Value.ToMills();
            url += $"&find[date][$gte]={fromMs}";
        }

        if (to.HasValue)
        {
            var toMs = to.Value.ToMills();
            url += $"&find[date][$lte]={toMs}";
        }

        return url;
    }

    private string BuildCreatedAtUrl(string collection, DateTime? from, DateTime? to, int? count = null)
    {
        var url = $"/api/v1/{collection}.json?count={count ?? _currentConfig.MaxCount}";

        if (from.HasValue)
            url += $"&find[created_at][$gte]={from.Value.ToUniversalTime():o}";

        if (to.HasValue)
            url += $"&find[created_at][$lte]={BackwardTimePager.CreatedAtUpperBound(to.Value)}";

        return url;
    }

    private Dictionary<string, string>? GetAuthHeaders() =>
        (_apiSecretHash ?? ApiSecretHeaderValue(_currentConfig.ApiSecret)) is { } hash
            ? new Dictionary<string, string> { ["api-secret"] = hash }
            : null;

    /// <summary>
    ///     The <c>api-secret</c> header for <paramref name="apiSecret"/>, or null when there is no
    ///     secret to send: a hash of an empty secret is a wrong secret, not an absent one.
    /// </summary>
    public static string? ApiSecretHeaderValue(string? apiSecret) =>
        string.IsNullOrWhiteSpace(apiSecret) ? null : ComputeApiSecretHash(apiSecret);

    internal static string ComputeApiSecretHash(string apiSecret)
    {
        if (IsAlreadySha1Hash(apiSecret))
            return apiSecret.ToLowerInvariant();

        return HashUtils.Sha1Hex(apiSecret);
    }

    private static bool IsAlreadySha1Hash(string value)
    {
        return value.Length == 40 && value.All(c => char.IsAsciiHexDigit(c));
    }

    /// <summary>
    ///     Whether a firewall in front of the site (a WAF such as Cloudflare's) answered an API request with a page of
    ///     its own that blocks it or asks for a challenge.
    /// </summary>
    /// <remarks>
    ///     Cloudflare names itself on every answer it passes on, also on a page of the site and on its own page for a
    ///     site that is down. It can add a script under <c>challenge-platform</c> to any of them. Those come with a 404
    ///     or a server error, where only what a challenge alone has counts.
    /// </remarks>
    private static bool IsWafChallengePage(HttpResponseMessage response, string body)
    {
        if (HeaderContains(response, "cf-mitigated", "challenge") || body.Contains("_cf_chl_", StringComparison.Ordinal))
            return true;

        if (response.StatusCode is HttpStatusCode.NotFound or >= HttpStatusCode.InternalServerError)
            return false;

        var isHtml = response.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true;
        return (isHtml && HeaderContains(response, "server", "cloudflare"))
            || (response.Headers.Contains("cf-ray") && body.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HeaderContains(HttpResponseMessage response, string name, string value) =>
        response.Headers.TryGetValues(name, out var values)
        && values.Any(v => v.Contains(value, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Nightscout connector service for syncing data from a Nightscout instance.
/// </summary>
public class NightscoutConnectorService : NightscoutConnectorServiceBase<NightscoutConnectorConfiguration>
{
    public NightscoutConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<NightscoutConnectorConfiguration> serverResolver,
        ILogger<NightscoutConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        IConnectorRegistration<NightscoutConnectorConfiguration> registration,
        RecordLookups lookups,
        ITenantAccessor tenant,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    ) : base(httpClient, serverResolver, logger, retryDelayStrategy, registration, lookups, tenant, timeProvider, publisher) { }
}
