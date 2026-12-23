using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyFitnessPal.Configurations;
using Nocturne.Connectors.MyFitnessPal.Mappers;
using Nocturne.Connectors.MyFitnessPal.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.MyFitnessPal.Services;

/// <summary>
/// Connector service for MyFitnessPal food diary data.
/// Reads the authenticated user's own diary through the mobile Apollo "query-envoy" GraphQL API,
/// which works for private diaries and is reachable where the <c>www</c> host is Cloudflare-blocked.
/// </summary>
public class MyFitnessPalConnectorService
    : TokenConnectorService<MyFitnessPalConnectorConfiguration, MyFitnessPalAuthTokenProvider>
{
    private readonly IConnectorConfigurationService _configService;
    private readonly MyFitnessPalFoodEntryMapper _mapper;
    private readonly ITherapySettingsResolver? _therapySettings;
    private readonly ITimezoneTimelineService? _timezoneTimeline;

    private TokenSession? _session;
    private string? _userId;

    public MyFitnessPalConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<MyFitnessPalConnectorConfiguration> serverResolver,
        ILogger<MyFitnessPalConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        MyFitnessPalAuthTokenProvider tokenProvider,
        [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null,
        ITherapySettingsResolver? therapySettings = null,
        ITimezoneTimelineService? timezoneTimeline = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _mapper = new MyFitnessPalFoodEntryMapper(logger);
        _therapySettings = therapySettings;
        _timezoneTimeline = timezoneTimeline;
    }

    public override string ServiceName => "MyFitnessPal";

    /// <summary>
    ///     The diary is read newest first until a page falls before the window, so a start before any
    ///     diary reads it to its first entry, within <see cref="MyFitnessPalConstants.MaxPagesPerSync"/>.
    /// </summary>
    protected override DateTime? HistoryStart(MyFitnessPalConnectorConfiguration config) => MyFitnessPalConstants.DiaryStart;

    /// <inheritdoc />
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        new Dictionary<string, IReadOnlyCollection<SyncDataType>> { [MyFitnessPalConstants.FullWalkStamp] = [SyncDataType.Food] };

    /// <inheritdoc />
    protected override bool NeedsSignIn(SyncRequest request, MyFitnessPalConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Contains(SyncDataType.Food);

    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        MyFitnessPalConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };

        // This override replaces the base's data-type dispatch, so the toggle it would have
        // honoured has to be checked here.
        var activeTypes = ResolveActiveTypes(request, config);
        if (!activeTypes.Contains(SyncDataType.Food))
        {
            _logger.LogInformation(
                "[{ConnectorSource}] Food sync is disabled; nothing to do", ConnectorSource);
            return result;
        }

        var clock = await ReadClockAsync(config, cancellationToken);

        // The food diary has no stored record to resume from, so a run with neither bound, the
        // scheduled one included, reads the diary's own window. The request carries UTC instants;
        // pin the kind so the window is not reinterpreted as local.
        var from = AsUtc(request.From ?? Clock.GetUtcNow().UtcDateTime.AddDays(-config.LookbackDays));

        // A background sync leaves the end open on purpose: clamping to "now" would discard
        // entries pre-logged for later today, whose resolved time is still in the future. The
        // diary does allow logging arbitrarily far ahead though, so keep a day's headroom rather
        // than importing next week's plan as if it had been eaten.
        var to = request.To.HasValue
            ? AsUtc(request.To.Value)
            : AsUtc(Clock.GetUtcNow().UtcDateTime.AddDays(1));

        var walkToEnd = await IsFullWalkDueAsync(cancellationToken);
        var read = await FetchDiaryAsync(config, clock, from, walkToEnd, cancellationToken);
        if (read == null)
        {
            result.Success = false;
            result.Errors.Add("Failed to fetch diary data from MyFitnessPal");
            return result;
        }

        var mealNames = await ResolveMealNamesAsync(read.Entries, clock, from, to, cancellationToken);

        // A re-correction moves what is stored and adds nothing: the diary goes back years further than a
        // scheduled run stores, and a withdrawn entry stays withdrawn.
        IReadOnlyDictionary<string, string>? stored = null;
        if (Recorrecting)
        {
            if (Publisher is not { IsAvailable: true } publisher)
            {
                RecordPublishOutcome(result, SyncDataType.Food, 0, success: false);
                return result;
            }

            stored = await publisher.Metadata.GetStoredFoodMealNamesAsync(ConnectorSource, cancellationToken);
        }

        var entries = stored is null ? read.Entries : read.Entries.Where(e => stored.ContainsKey(e.Id));
        var withoutCarbs = new List<string>();
        var foodEntryImports = _mapper.Map(entries, clock, from, to, mealNames, stored, withoutCarbs);
        if (withoutCarbs.Count > 0)
        {
            result.ItemsUnreadable += withoutCarbs.Count;
            _logger.LogWarning(
                "[{ConnectorSource}] Left out {Count} food entries with no carbs value", ConnectorSource, withoutCarbs.Count);
        }

        await PublishRecordTypeAsync(result, activeTypes, foodEntryImports,
            config, cancellationToken,
            context: $"since {from:yyyy-MM-dd}");

        // Outside the publish branch: a window the user has emptied maps to no imports at all, and
        // that case still has to withdraw every entry stored for it. Not in a re-correction: over the whole
        // diary, an entry edited during the read or sent with no usable date could be withdrawn, and no later
        // re-correction would restore it.
        if (stored is null && result.Success && Publisher is { IsAvailable: true })
        {
            await WithdrawDeletedEntriesAsync(read, from, to, cancellationToken);

            // Record the walk only once it has been acted on, so a run that failed before
            // reconciling is retried rather than counting against the schedule.
            if (read.WalkedEntireDiary)
                await SetResumeStampAsync(MyFitnessPalConstants.FullWalkStamp, Clock.GetUtcNow().UtcDateTime, cancellationToken);
        }

        if (stored is not null && read.CutShort && result.Success && !stored.Keys.All(read.Ids.Contains))
        {
            result.UnreadBefore = read.OldestChange;
            RecordNamedFailure(result, ConnectorSyncReason.ReimportCutShort, "The re-import did not reach every stored entry");
        }

        return result;
    }

    /// <summary>
    ///     Reads the clock the diary's times are read with. A zone that cannot be read fails the run:
    ///     entries read as UTC meanwhile would be stored at the wrong hour.
    /// </summary>
    private async Task<MyFitnessPalClock> ReadClockAsync(
        MyFitnessPalConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var tenantZone = MyFitnessPalClock.NeedsTenantZone(config.TimezoneOffset)
            ? await TenantZone.ReadAsync(_timezoneTimeline, _therapySettings, cancellationToken)
            : new TenantZone(null, null);
        var clock = new MyFitnessPalClock(config.TimezoneOffset, tenantZone);

        if (clock.ReadsAsUtc)
            _logger.LogWarning(
                "[{ConnectorSource}] No time zone covers some diary times; reading them as UTC", ConnectorSource);

        await RememberTimeZoneAsync(clock.InUseAt(Clock.GetUtcNow().UtcDateTime), cancellationToken);
        return clock;
    }

    private static DateTimeOffset AsUtc(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static DateTimeOffset? LastChanged(MfpFoodDiaryEntryEdge edge) =>
        UploaderTimestamp.TryParse(edge.FoodDiaryEntryEdgeSync?.LastModifiedAt, out var changed)
            ? changed.ToUniversalTime()
            : null;

    private static DateOnly? ParseEntryDate(string? date) =>
        DateOnly.TryParse(date, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    /// <summary>
    /// Whether this sync should read the diary all the way back rather than stopping once the
    /// window looks covered.
    /// </summary>
    /// <remarks>
    /// Withdrawing an entry requires proof it is gone, and only a read that reached the first entry
    /// provides it. A connector with no stamp walks: one that has never completed a walk has never
    /// reconciled.
    /// </remarks>
    public async Task<bool> IsFullWalkDueAsync(CancellationToken cancellationToken) =>
        FullWalkSchedule.IsDue(
            await ResumeStampAsync(MyFitnessPalConstants.FullWalkStamp, cancellationToken),
            MyFitnessPalConstants.FullWalkInterval,
            Clock.GetUtcNow());

    /// <summary>
    /// Takes the session and the MyFitnessPal user id the GraphQL API requires.
    /// </summary>
    protected override async Task<bool> CompleteSignInAsync(
        MyFitnessPalConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var cached = await TokenProvider.GetCachedSessionAsync();
        var metadata = cached?.Metadata;

        _session = session;
        _userId = metadata?.GetValueOrDefault(MyFitnessPalAuthTokenProvider.UserIdMetadataKey)
                  ?? config.UserId;

        var refreshToken = metadata?.GetValueOrDefault(MyFitnessPalAuthTokenProvider.RefreshTokenMetadataKey);
        if (!string.IsNullOrEmpty(refreshToken))
            config.RefreshToken = refreshToken;

        // The token answer names no account on a refresh, and the provider then gives the stored ID.
        (ConnectorSyncReason Reason, string Detail)? refusal = string.IsNullOrEmpty(_userId)
            ? (ConnectorSyncReason.SignInUnavailable, "MyFitnessPal did not say which account the sign-in belongs to")
            : ConnectorHeaderValue.Carries(_userId)
                ? null
                : _userId == config.UserId
                    ? (ConnectorSyncReason.SignInSavedAccountUnusable, "the saved account ID cannot be sent in a header")
                    : (ConnectorSyncReason.SignInUnavailable, "MyFitnessPal gave an account ID that cannot be sent in a header");

        if (refusal is null)
            config.UserId = _userId;

        // Persist here rather than at the end of the sync, and before a refused account ends it.
        // MyFitnessPal invalidates the old refresh token as soon as it issues a new one, so skipping
        // the write would leave an account configured without a password unable to authenticate
        // again. A refused ID is left out: config.UserId still holds the stored one.
        await PersistSecretsIfChangedAsync(config, cancellationToken);

        if (refusal is not null)
        {
            // The cached session holds the refused ID, so the next sync signs in again.
            TokenProvider.InvalidateToken();
            TrackFailedAuthentication(refusal.Value.Reason, refusal.Value.Detail);
            return false;
        }

        TrackSuccessfulRequest();
        return true;
    }

    /// <summary>
    /// Reads the diary backwards from the newest entry until the requested window is covered.
    /// </summary>
    /// <remarks>
    /// Deliberately not an incremental sync-down. Meal names are recovered by reconciling a day's
    /// entries against that day's totals from the legacy diary, which only works given the whole
    /// day: a cursor-driven delta would deliver a day in pieces and never reconcile. Re-reading the
    /// window each sync also means an entry that is edited, or that falls outside the window and
    /// later moves into it, is picked up rather than being passed over for good.
    /// </remarks>
    private async Task<DiaryRead?> FetchDiaryAsync(
        MyFitnessPalConnectorConfiguration config,
        MyFitnessPalClock clock,
        DateTimeOffset from,
        bool walkToEnd,
        CancellationToken cancellationToken)
    {
        var entries = new List<MfpFoodDiaryEntryNode>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? oldestChange = null;
        string? before = null;
        var preWindowPages = 0;

        for (var page = 0; page < MyFitnessPalConstants.MaxPagesPerSync; page++)
        {
            var cursor = before;
            var connection = await ExecuteWithRetryAsync(
                async () => await FetchDiaryPageAsync(cursor, cancellationToken),
                maxRetries: config.MaxRetryAttempts,
                operationName: "FetchMyFitnessPalDiaryPage",
                cancellationToken: cancellationToken
            );

            if (connection == null)
                return null;

            DateTimeOffset?[] changes = [oldestChange, .. connection.FoodDiaryEntryEdges.Select(LastChanged)];
            oldestChange = changes.Min();
            ids.UnionWith(connection.FoodDiaryEntryEdges.Select(edge => edge.FoodDiaryEntryNode?.Id).OfType<string>());

            // Deleted entries and non-active states carry none of the ActiveFoodDiaryEntry fields,
            // and an entry with no parseable date cannot be placed in the window.
            var dated = connection.FoodDiaryEntryEdges
                .Where(edge => !string.Equals(
                    edge.FoodDiaryEntryEdgeSync?.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
                .Select(edge => edge.FoodDiaryEntryNode)
                .OfType<MfpFoodDiaryEntryNode>()
                .Select(node => (Node: node, Date: ParseEntryDate(node.Date)))
                .Where(entry => entry.Date != null)
                .ToList();

            entries.AddRange(dated.Select(entry => entry.Node));

            DateOnly? newestOnPage = dated.Count == 0
                ? null
                : dated.Max(entry => entry.Date!.Value);

            before = connection.FoodDiaryEntryPaging?.StartCursor;

            // Running out of pages is the one outcome that proves the read saw the whole diary.
            if (connection.FoodDiaryEntryPaging?.HasPreviousPage != true)
                return new DiaryRead(entries, ids, WalkedEntireDiary: true);

            // More pages exist but no cursor leads to them: a truncated or malformed response, not
            // the end of the diary.
            if (string.IsNullOrEmpty(before))
            {
                _logger.LogWarning(
                    "[{ConnectorSource}] Diary paging claimed a previous page but supplied no cursor",
                    ConnectorSource);
                return new DiaryRead(entries, ids, WalkedEntireDiary: false, CutShort: true, oldestChange);
            }

            // On a full walk nothing short of the end of the diary will do, so the lookahead that
            // normally cuts the read short is set aside.
            if (walkToEnd)
                continue;

            // Pages run newest first, but their order tracks modification rather than diary date,
            // so a block of recently edited old entries can sit ahead of the window. Read a few
            // pages past the first that falls entirely before the window rather than stopping at
            // it. A page with no dated entries — an all-deletions page — is evidence either way,
            // so it neither ends the walk nor resets the count.
            if (newestOnPage == null)
                continue;

            preWindowPages = clock.EndsBefore(newestOnPage.Value, from) ? preWindowPages + 1 : 0;
            if (preWindowPages >= MyFitnessPalConstants.PreWindowPageLookahead)
                return new DiaryRead(entries, ids, WalkedEntireDiary: false);
        }

        _logger.LogWarning(
            "[{ConnectorSource}] Stopped after {MaxPages} pages without reaching {WindowStart:yyyy-MM-dd}",
            ConnectorSource,
            MyFitnessPalConstants.MaxPagesPerSync,
            from);

        return new DiaryRead(entries, ids, WalkedEntireDiary: false, CutShort: true, oldestChange);
    }

    /// <summary>
    /// The entries a diary read produced, and whether the walk reached the end of the diary.
    /// </summary>
    /// <remarks>
    /// Only a walk that ran out of pages establishes that an entry it never mentioned no longer
    /// exists. Stopping early does not: pages are ordered by modification rather than diary date,
    /// so an entry belonging to a day the walk has already passed can sit further back, behind the
    /// point where the lookahead gave up.
    /// </remarks>
    /// <param name="Entries">The dated entries read.</param>
    /// <param name="Ids">
    /// Every entry the source answered for. One it reports as deleted or with no usable date is not moved,
    /// but reading further would not change that, so it counts as reached.
    /// </param>
    /// <param name="WalkedEntireDiary">Whether the walk ran out of pages.</param>
    /// <param name="CutShort">Whether the walk ended before the window it was asked for was covered.</param>
    /// <param name="OldestChange">
    /// When the entry changed longest ago of those read was last changed, a deleted one included, for a
    /// walk that was cut short. Pages run newest change first, so what it did not read was last changed
    /// no later.
    /// </param>
    private sealed record DiaryRead(
        List<MfpFoodDiaryEntryNode> Entries,
        HashSet<string> Ids,
        bool WalkedEntireDiary,
        bool CutShort = false,
        DateTimeOffset? OldestChange = null);

    /// <summary>
    /// Marks entries the user has since deleted in MyFitnessPal as deleted here too.
    /// </summary>
    /// <remarks>
    /// Deleting an entry is how a mis-logged meal gets corrected, and publishing is an upsert, so
    /// nothing else retires the stored copy or the match suggestion it keeps producing. The sync
    /// stream's DELETE tombstones never arrive on the cursorless read this connector performs — a
    /// full walk of a real account returned 1395 edges, every one an UPSERT — leaving absence from
    /// a read as the only evidence, and only conclusive once the read reached the end of the diary.
    /// An account whose history outgrows the page budget stops propagating deletions.
    /// </remarks>
    private async Task WithdrawDeletedEntriesAsync(
        DiaryRead read,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (!read.WalkedEntireDiary || read.Entries.Count == 0)
        {
            _logger.LogDebug(
                "[{ConnectorSource}] Skipping deletion reconciliation: the read did not reach the end of the diary",
                ConnectorSource);
            return;
        }

        // Every entry the read saw, not just the ones that mapped into the window. The mapped set is
        // filtered on a consumed time this connector fabricates from the meal name, so an entry
        // whose meal name changed between cycles can move hours and fall outside the window while
        // still existing upstream. Comparing against that set would read the move as a deletion.
        await Publisher!.Metadata.ReconcileConnectorFoodEntriesAsync(
            read.Entries.Select(e => e.Id),
            from,
            to,
            ConnectorSource, WriteOrigin.Live,
            cancellationToken);
    }

    /// <summary>
    /// Resolves a meal name for each entry falling inside the sync window.
    /// </summary>
    /// <remarks>
    /// The GraphQL sync carries no meal, so the legacy diary is fetched for each day that has
    /// entries and the two are reconciled per day. A day the reconciliation cannot settle is left
    /// unnamed rather than guessed at, and a failed request only costs that day its meal names.
    /// Past the request budget the oldest days go unnamed rather than the whole window: a
    /// <see cref="MyFitnessPalConnectorConfiguration.LookbackDays"/> of a year is configurable, and
    /// abandoning every day at once would leave a permanently unnamed diary.
    /// </remarks>
    private async Task<IReadOnlyDictionary<string, string>> ResolveMealNamesAsync(
        List<MfpFoodDiaryEntryNode> entries,
        MyFitnessPalClock clock,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, string>();

        var days = entries
            .Where(e => ParseEntryDate(e.Date) is { } date && clock.Overlaps(date, from, to))
            .GroupBy(e => e.Date!)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var budgeted = SelectDaysToName(days.Keys);
        if (budgeted.Count < days.Count)
        {
            _logger.LogInformation(
                "[{ConnectorSource}] {Days} days in window exceeds the {Max} day meal-name budget; naming the most recent {Named} and importing the rest unnamed",
                ConnectorSource,
                days.Count,
                MyFitnessPalConstants.MaxDiaryDaysPerSync,
                budgeted.Count);
        }

        foreach (var date in budgeted)
        {
            var day = days[date];
            var meals = await FetchDiaryMealsAsync(date, cancellationToken);
            if (meals == null)
                continue;

            var attributed = MyFitnessPalMealAttributor.Attribute(day, meals);
            if (attributed.Count == 0)
            {
                _logger.LogDebug(
                    "[{ConnectorSource}] Could not attribute meals for {Date}; importing that day unnamed",
                    ConnectorSource,
                    date);
                continue;
            }

            foreach (var (entryId, mealName) in attributed)
                resolved[entryId] = mealName;
        }

        return resolved;
    }

    /// <summary>
    /// Picks the days a sync spends its meal-name request budget on: the most recent ones.
    /// </summary>
    /// <remarks>
    /// Days are ISO <c>yyyy-MM-dd</c>, so an ordinal sort is chronological. Overspending the budget
    /// on the oldest days would leave the days a user is actually looking at unnamed, and abandoning
    /// the whole window past the budget leaves a long <c>LookbackDays</c> permanently unnamed.
    /// </remarks>
    public static List<string> SelectDaysToName(IEnumerable<string> daysWithEntries) =>
        [.. daysWithEntries
            .OrderByDescending(d => d, StringComparer.Ordinal)
            .Take(MyFitnessPalConstants.MaxDiaryDaysPerSync)];

    private async Task<List<MfpDiaryItem>?> FetchDiaryMealsAsync(
        string date,
        CancellationToken cancellationToken)
    {
        var url = $"{MyFitnessPalConstants.Servers.Auth}{MyFitnessPalConstants.Endpoints.Diary}"
                  + $"?entry_date={Uri.EscapeDataString(date)}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuthHeaders(request);

        try
        {
            var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // Same reasoning as the GraphQL path: only a 401 drops the token, since a 403 here
                // is more likely a WAF block.
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    TokenProvider.InvalidateToken();

                _logger.LogWarning(
                    "MyFitnessPal diary for {Date} returned HTTP {StatusCode}",
                    date,
                    (int)response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var parsed = JsonSerializer.Deserialize<MfpDiaryResponse>(body);

            return parsed?.Items
                .Where(i => string.Equals(i.Type, "diary_meal", StringComparison.Ordinal))
                .ToList();
        }
        // Losing one day costs that day its meal names; it must never fail the whole sync.
        catch (OperationCanceledException ex) when (CallerCancellation.IsTimeout(ex, cancellationToken))
        {
            // An HttpClient timeout surfaces as TaskCanceledException without the token being set.
            _logger.LogWarning(ex, "MyFitnessPal diary request for {Date} timed out", date);
            return null;
        }
        catch (OutboundRefusedException ex) when (ex.IsFinal)
        {
            TrackRefusedRequest(ex, $"The diary request for {date}");
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "MyFitnessPal diary request for {Date} failed", date);
            return null;
        }
        catch (JsonException ex)
        {
            // A WAF interstitial served with a 200 parses as anything but the expected document.
            _logger.LogWarning(ex, "MyFitnessPal diary for {Date} was not valid JSON", date);
            return null;
        }
    }

    private async Task<MfpFoodDiaryEntryConnection?> FetchDiaryPageAsync(
        string? before,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            operationName = MyFitnessPalConstants.SyncFoodDiaryEntriesOperationName,
            query = MyFitnessPalConstants.SyncFoodDiaryEntriesDocument,
            variables = BuildVariables(before),
        };

        var url = $"{MyFitnessPalConstants.Servers.GraphQl}{MyFitnessPalConstants.Endpoints.GraphQl}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload),
        };
        AddAuthHeaders(request);

        var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            // Drop the cached token so the next sync re-authenticates. Without this a token the
            // server has already rejected stays cached for its full nominal lifetime. Only on 401:
            // a 403 here is more likely a WAF block, and re-minting a good token every cycle
            // risks MyFitnessPal rate-limiting the login itself.
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                TokenProvider.InvalidateToken();

            _logger.LogError(
                "MyFitnessPal GraphQL returned HTTP {StatusCode}: {ResponseBody}",
                (int)response.StatusCode,
                ColumnText.Fit(body, 500));
            throw new HttpRequestException(
                $"MyFitnessPal GraphQL returned HTTP {(int)response.StatusCode}",
                null,
                response.StatusCode);
        }

        var parsed = JsonSerializer.Deserialize<MfpGraphQlResponse<MfpBatchSyncData>>(body);

        if (parsed?.Errors is { Count: > 0 } errors)
        {
            _logger.LogError(
                "MyFitnessPal GraphQL returned errors: {Errors}",
                string.Join("; ", errors.Select(e => e.Message)));
            return null;
        }

        return parsed?.Data?.BatchSync?.FoodDiaryEntryConnection;
    }

    /// <summary>
    /// Builds the <c>batchSync</c> input for a page read backwards from the newest entry.
    /// Absent values are omitted rather than sent as null, matching how the mobile client
    /// serializes its optional inputs. <c>syncCursors</c> is required even when empty.
    /// </summary>
    public static Dictionary<string, object?> BuildVariables(string? before)
    {
        var syncCursors = new Dictionary<string, object?>();

        var pagination = new Dictionary<string, object?> { ["last"] = MyFitnessPalConstants.PageSize };
        if (!string.IsNullOrEmpty(before))
            pagination["before"] = before;

        return new Dictionary<string, object?>
        {
            ["input"] = new Dictionary<string, object?>
            {
                ["syncResources"] = new Dictionary<string, object?>
                {
                    ["foodDiaryEntrySyncResource"] = new Dictionary<string, object?>
                    {
                        ["paginationInput"] = pagination,
                        ["syncCursors"] = syncCursors,
                    },
                },
            },
        };
    }

    /// <summary>
    /// Applies the headers both MyFitnessPal hosts require. <c>client-metadata</c> is mandatory:
    /// without it the GraphQL endpoint rejects the request after validation, not before, which
    /// makes the failure look like a schema problem.
    /// </summary>
    private void AddAuthHeaders(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_session!.Token}");
        request.Headers.TryAddWithoutValidation(MyFitnessPalConstants.Headers.UserId, _userId);
        request.Headers.TryAddWithoutValidation(
            MyFitnessPalConstants.Headers.ClientId, MyFitnessPalConstants.ClientId);
        request.Headers.TryAddWithoutValidation(
            MyFitnessPalConstants.Headers.ClientMetadata, BuildClientMetadata());
    }

    private static string BuildClientMetadata()
    {
        var json =
            $"{{\"device-id\": \"{DeviceId}\",\"app-version\": \"{MyFitnessPalConstants.AppVersion}\"}}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// Stable per-process device identifier; MyFitnessPal only echoes it back in telemetry.
    /// </summary>
    private static readonly string DeviceId = Guid.NewGuid().ToString();

    /// <summary>
    /// Writes back the values MyFitnessPal rotates or derives. Secrets are stored as a single
    /// document, so the existing entries are read first and merged rather than replaced.
    /// </summary>
    private async Task PersistSecretsIfChangedAsync(
        MyFitnessPalConnectorConfiguration config,
        CancellationToken cancellationToken)
    {
        // The derived user id is kept in the secrets document: MergeSecretsAsync merges, whereas
        // writing configuration back from a background sync would replace the document the user
        // edits.
        var updates = new Dictionary<string, string?>
        {
            ["refreshToken"] = config.RefreshToken,
            ["userId"] = config.UserId,
        };

        if (await _configService.TryPersistSecretsAsync("MyFitnessPal", updates, _logger, cancellationToken))
            _logger.LogInformation("[{ConnectorSource}] Persisted updated connector state", ConnectorSource);
    }

}
