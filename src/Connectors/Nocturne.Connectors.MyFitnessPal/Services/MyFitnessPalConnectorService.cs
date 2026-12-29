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
        var owedFrom = await ResumeStampAsync(ConnectorReimport.FromStamp, cancellationToken);
        var lookbackStart = Clock.GetUtcNow().UtcDateTime.AddDays(-config.LookbackDays);
        var from = AsUtc(request.From ?? TimeBounds.Earlier(lookbackStart, owedFrom - MyFitnessPalConstants.ReimportMargin));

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
            RecordFetchFailure(result, "Failed to fetch diary data from MyFitnessPal", RequestFailure);
            return result;
        }

        // A re-correction moves what is stored and adds nothing: the diary goes back years further than a
        // scheduled run stores, and a withdrawn entry stays withdrawn.
        IReadOnlyDictionary<string, StoredFoodEntry>? stored = null;
        if (Recorrecting)
        {
            if (Publisher is not { IsAvailable: true } publisher)
            {
                RecordPublishOutcome(result, SyncDataType.Food, 0, success: false);
                return result;
            }

            stored = await publisher.Metadata.GetStoredFoodEntriesAsync(ConnectorSource, cancellationToken);
        }

        var mealNames = await ResolveMealNamesAsync(read.Entries, clock, from, to, stored, cancellationToken);
        var entries = stored is null ? read.Entries : read.Entries.Where(e => stored.ContainsKey(e.Id));
        var storedMealNames = stored is null
            ? await StoredMealNamesOfMovedAsync(read.Entries, clock, from, to, mealNames, cancellationToken)
            : stored.ToDictionary(e => e.Key, e => e.Value.MealName, StringComparer.Ordinal);
        var moved = stored is null
            ? storedMealNames.Keys.ToHashSet(StringComparer.Ordinal)
            : entries.Where(e => !IsOnDay(clock, ParseEntryDate(e.Date)!.Value, stored[e.Id].ConsumedAt))
                .Select(e => e.Id)
                .ToHashSet(StringComparer.Ordinal);
        var foodEntryImports = _mapper.Map(entries, clock, from, to, mealNames, storedMealNames, moved);
        // Only an entry with no usable date is left out, so any date ends its note, also one outside the window.
        foreach (var id in read.Entries.Select(entry => entry.Id).Concat(read.Deleted))
            Unread.AddRead(MyFitnessPalFoodEntryMapper.KeyOf(id));
        if (read is { CoversDiary: true, Unreadable: 0 })
            Unread.AddReadAll(UnreadRecordKind.Record, read.Present.Select(MyFitnessPalFoodEntryMapper.KeyOf).ToHashSet());

        if (stored is not null)
            foodEntryImports.ForEach(import => import.IsRecorrection = true);

        // No date tells whether one is in the window, so a sync reports each it reads.
        var undated = (stored is null ? read.Undated : StoredInWindow().Where(read.Undated.Contains))
            .Except(read.Entries.Select(entry => entry.Id))
            .Select(id => new FeedRecord(MyFitnessPalFoodEntryMapper.KeyOf(id), At: null, IsUnread: true)).ToList();
        if (Unread.Take(UnreadRecordKind.Record, undated) > 0)
            _logger.LogWarning(
                "[{ConnectorSource}] Left out {Count} food entries with no usable date. One that is stored keeps its old time",
                ConnectorSource, undated.Count);

        if (Unread.Take(UnreadRecordKind.Record, MyFitnessPalFoodEntryMapper.WithoutId(read.Unreadable)) > 0)
            _logger.LogWarning(
                "[{ConnectorSource}] Left out {Count} food entries that came with no id", ConnectorSource, read.Unreadable);

        // A bound the caller named is a request for that range, suggestions included.
        if (owedFrom is not null && request.IsCatchUp)
            foreach (var import in foodEntryImports.Where(import => import.ConsumedAt < AsUtc(lookbackStart)))
                import.IsHistory = true;

        await PublishRecordTypeAsync(result, activeTypes, foodEntryImports,
            config, cancellationToken,
            context: $"since {from:yyyy-MM-dd}");

        if (stored is null && result.Success && Publisher is { IsAvailable: true })
            await MoveEntriesOffTheirOldDayAsync(result, activeTypes, config, clock, read, from, to, cancellationToken);

        // Outside the publish branch: a window the user has emptied maps to no imports at all, and
        // that case still has to withdraw every entry stored for it. Not in a re-correction, which corrects
        // times and withdraws nothing.
        if (stored is null && result.Success && Publisher is { IsAvailable: true })
        {
            // Record the walk only once it has been acted on, so the next run walks again after one that
            // could not withdraw, rather than counting that one against the schedule.
            if (await WithdrawDeletedEntriesAsync(config, clock, read, from, to, cancellationToken)
                && read.WalkedEntireDiary)
                await SetResumeStampAsync(MyFitnessPalConstants.FullWalkStamp, Clock.GetUtcNow().UtcDateTime, cancellationToken);
        }

        // A read that stopped at the page limit would stop there again.
        if (stored is null && owedFrom is { } owed && from <= AsUtc(owed) && request.To is null && result.Success && !read.LostCursor
            && Publisher is { IsAvailable: true })
            await SetResumeStampAsync(ConnectorReimport.FromStamp, null, cancellationToken);

        if (read.WalkedEntireDiary || !result.Success)
            return result;

        if (stored is null)
        {
            if (!read.WindowCovered)
                RecordNamedFailure(result, ConnectorSyncReason.SyncCutShort, "The diary read stopped before it covered the requested range");
        }
        else if (!StoredInWindow().All(read.Ids.Contains))
        {
            result.UnreadBefore = read.OldestChange;
            RecordNamedFailure(result, ConnectorSyncReason.ReimportCutShort, "The re-import did not reach every stored entry");
        }

        return result;

        IEnumerable<string> StoredInWindow() =>
            stored.Where(e => e.Value.ConsumedAt >= from && e.Value.ConsumedAt <= to).Select(e => e.Key);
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
    /// Leaves out a stored refresh token and user id of another username, so the password of the
    /// configured one is used (<see cref="AccountBoundRefreshToken.UnlessAnothers"/>).
    /// </summary>
    protected override Task PrepareSignInAsync(
        MyFitnessPalConnectorConfiguration config, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(config.RefreshToken)
            && AccountBoundRefreshToken.UnlessAnothers(config.Username, config.RefreshToken, config.RefreshTokenUsername) is null)
        {
            config.RefreshToken = null;
            config.UserId = null;
        }

        return Task.CompletedTask;
    }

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
        var undated = new HashSet<string>(StringComparer.Ordinal);
        var unreadable = 0;
        var datedIds = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? oldestChange = null;
        string? before = null;
        var preWindowPages = 0;
        var windowCovered = false;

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

            var edges = connection.FoodDiaryEntryEdges.OfType<MfpFoodDiaryEntryEdge>().ToList();
            DateTimeOffset?[] changes = [oldestChange, .. edges.Select(LastChanged)];
            oldestChange = changes.Min();
            ids.UnionWith(edges.Select(edge => edge.FoodDiaryEntryNode?.Id).OfType<string>().Where(id => id.Length > 0));

            // Deleted entries and non-active states carry none of the ActiveFoodDiaryEntry fields,
            // and an entry with no parseable date cannot be placed in the window.
            var kept = edges
                .Where(edge => !string.Equals(
                    edge.FoodDiaryEntryEdgeSync?.Operation, "DELETE", StringComparison.OrdinalIgnoreCase))
                .Select(edge => edge.FoodDiaryEntryNode)
                .ToList();
            var identified = kept.Where(node => !string.IsNullOrEmpty(node?.Id)).OfType<MfpFoodDiaryEntryNode>().ToList();
            unreadable += connection.FoodDiaryEntryEdges.Count - edges.Count + kept.Count - identified.Count;
            var active = identified
                .Select(node => (Node: node, Date: ParseEntryDate(node.Date)))
                .ToList();
            var dated = active.Where(entry => entry.Date != null).ToList();
            undated.UnionWith(active
                .Where(entry => entry.Date == null
                    && entry.Node.TypeName is null or MyFitnessPalConstants.ActiveEntryType)
                .Select(entry => entry.Node.Id));

            // Pages run newest change first, so the first of two copies of an entry is the current one.
            entries.AddRange(dated.Select(entry => entry.Node).Where(node => datedIds.Add(node.Id)));

            DateOnly? newestOnPage = dated.Count == 0
                ? null
                : dated.Max(entry => entry.Date!.Value);

            before = connection.FoodDiaryEntryPaging?.StartCursor;

            // Running out of pages is the one outcome that proves the read saw the whole diary.
            if (connection.FoodDiaryEntryPaging?.HasPreviousPage == false)
                return new DiaryRead(entries, undated, ids, unreadable, WalkedEntireDiary: true, windowCovered, oldestChange);

            // Pages run newest first, but their order tracks modification rather than diary date,
            // so a block of recently edited old entries can sit ahead of the window. Read a few
            // pages past the first that falls entirely before the window rather than stopping at
            // it. A page with no dated entries (all deletions) is no evidence either way, so it
            // neither ends the walk nor resets the count.
            if (newestOnPage is { } newest)
            {
                preWindowPages = clock.EndsBefore(newest, from) ? preWindowPages + 1 : 0;
                windowCovered |= preWindowPages >= MyFitnessPalConstants.PreWindowPageLookahead;
            }

            // More pages can exist but no cursor leads to them: a truncated or malformed response, not
            // the end of the diary.
            if (string.IsNullOrEmpty(before))
            {
                _logger.LogWarning(
                    "[{ConnectorSource}] Diary paging gave no cursor and did not say that the diary ends here",
                    ConnectorSource);
                return new DiaryRead(entries, undated, ids, unreadable, WalkedEntireDiary: false, windowCovered, oldestChange)
                {
                    LostCursor = true,
                };
            }

            // On a full walk nothing short of the end of the diary will do, so the lookahead that
            // normally ends the read is set aside.
            if (windowCovered && !walkToEnd)
                return new DiaryRead(entries, undated, ids, unreadable, WalkedEntireDiary: false, windowCovered, oldestChange);
        }

        _logger.LogWarning(
            "[{ConnectorSource}] Stopped after {MaxPages} pages without reaching the end of the diary; window from {WindowStart:yyyy-MM-dd} covered: {WindowCovered}",
            ConnectorSource,
            MyFitnessPalConstants.MaxPagesPerSync,
            from,
            windowCovered);

        return new DiaryRead(entries, undated, ids, unreadable, WalkedEntireDiary: false, windowCovered, oldestChange);
    }

    /// <summary>
    /// The entries a diary read produced, and whether the walk reached the end of the diary.
    /// </summary>
    /// <remarks>
    /// Only a walk that ran out of pages is evidence that an entry it never mentioned no longer
    /// exists. Stopping early is not: pages are ordered by modification rather than diary date,
    /// so an entry belonging to a day the walk has already passed can sit further back, behind the
    /// point where the lookahead gave up.
    /// </remarks>
    /// <param name="Entries">The dated entries read, each once.</param>
    /// <param name="Undated">The entries the source still has and gave no usable date for.</param>
    /// <param name="Ids">
    /// Every entry the source answered for. One it reports as deleted or with no usable date is not moved,
    /// but reading further would not change that, so it counts as reached.
    /// </param>
    /// <param name="Unreadable">
    /// How many entries came with no id and were not reported as deleted. The source still has each, and nothing says
    /// which stored entry it is.
    /// </param>
    /// <param name="WalkedEntireDiary">Whether the walk ran out of pages.</param>
    /// <param name="WindowCovered">
    /// Whether the walk read the lookahead past the window, where one with no full walk due stops. A walk that
    /// ran out of pages covers any window without it.
    /// </param>
    /// <param name="OldestChange">
    /// When the entry changed longest ago of those read was last changed, a deleted one included.
    /// Pages run newest change first, so what the walk did not read was last changed no later.
    /// </param>
    private sealed record DiaryRead(
        List<MfpFoodDiaryEntryNode> Entries,
        HashSet<string> Undated,
        HashSet<string> Ids,
        int Unreadable,
        bool WalkedEntireDiary,
        bool WindowCovered,
        DateTimeOffset? OldestChange)
    {
        /// <summary>
        /// Every entry the source still has, not just the ones that mapped into the window. The mapped set is
        /// filtered on a consumed time this connector fabricates from the meal name, so an entry whose meal name
        /// changed between cycles can move hours and fall outside the window while still existing upstream.
        /// Comparing against that set would read the move as a deletion.
        /// </summary>
        public IEnumerable<string> Present => Entries.Select(e => e.Id).Concat(Undated);

        /// <summary>The entries the source reports as deleted.</summary>
        public IEnumerable<string> Deleted => Ids.Except(Present);

        /// <summary>Whether the read stopped at an answer that names an earlier page and gives no cursor to it.</summary>
        public bool LostCursor { get; init; }

        /// <summary>Whether the read reached the first entry of a diary that has any.</summary>
        public bool CoversDiary => WalkedEntireDiary && Ids.Count > 0;
    }

    /// <summary>
    /// Takes the entries stored in the window that the diary now has outside it off their old day: one the person
    /// moved is not imported, and <see cref="DiaryRead.Present"/> keeps it from being withdrawn.
    /// </summary>
    /// <remarks>
    /// Each goes to its new time on its own row, as a sync over that day would store it, but for one planned
    /// further ahead than a scheduled run imports. That one is withdrawn, and the run that reaches its day
    /// restores it. The source answered for each of them, so neither needs a full read of the diary.
    /// </remarks>
    private async Task MoveEntriesOffTheirOldDayAsync(
        SyncResult result,
        HashSet<SyncDataType> activeTypes,
        MyFitnessPalConnectorConfiguration config,
        MyFitnessPalClock clock,
        DiaryRead read,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var outside = read.Entries.Where(e => IsOutside(e, from, to)).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        if (outside.Count == 0)
            return;

        var store = Publisher!.Metadata;
        var notInWindow = await store.FindMissingConnectorFoodEntriesAsync(
            read.Present.Except(outside), from, to, ConnectorSource, cancellationToken);
        var moved = (notInWindow ?? []).Where(outside.Contains).ToHashSet(StringComparer.Ordinal);
        if (moved.Count == 0)
            return;

        var headroom = AsUtc(Clock.GetUtcNow().UtcDateTime.AddDays(1));
        var planned = read.Entries
            .Where(e => moved.Contains(e.Id) && IsOutside(e, DateTimeOffset.MinValue, headroom))
            .Select(e => e.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (planned.Count > 0)
        {
            await store.ReconcileConnectorFoodEntriesAsync(
                read.Present.Concat(notInWindow!).Except(planned), from, to, ConnectorSource, WriteOrigin.Live, cancellationToken);
            moved.ExceptWith(planned);
        }

        if (moved.Count == 0)
            return;

        var rows = (await store.GetStoredFoodEntriesAsync(ConnectorSource, cancellationToken))
            .Where(e => moved.Contains(e.Key))
            .ToDictionary(StringComparer.Ordinal);
        var mealNames = await ResolveMealNamesAsync(
            read.Entries, clock, DateTimeOffset.MinValue, headroom, rows, cancellationToken);
        var imports = _mapper.Map(
            read.Entries.Where(e => rows.ContainsKey(e.Id)), clock, DateTimeOffset.MinValue, headroom, mealNames,
            rows.ToDictionary(e => e.Key, e => e.Value.MealName, StringComparer.Ordinal), moved);
        foreach (var import in imports)
            Unread.AddRead(MyFitnessPalFoodEntryMapper.KeyOf(import.ExternalEntryId));
        await PublishRecordTypeAsync(result, activeTypes, imports, config, cancellationToken, context: "moved to another day");

        // An inferred time can be hours off, so one is outside only when its whole day is.
        bool IsOutside(MfpFoodDiaryEntryNode entry, DateTimeOffset start, DateTimeOffset end)
        {
            var date = ParseEntryDate(entry.Date)!.Value;
            var (at, isInferred) = MyFitnessPalFoodEntryMapper.ResolveConsumedAt(entry, date, mealName: null, clock);
            return isInferred ? !clock.Overlaps(date, start, end) : at < start || at > end;
        }
    }

    /// <summary>
    /// Marks entries the user has since deleted in MyFitnessPal as deleted here too.
    /// </summary>
    /// <remarks>
    /// Deleting an entry is how a mis-logged meal gets corrected, and publishing is an upsert, so
    /// nothing else retires the stored copy or the match suggestion it keeps producing. The sync
    /// stream's DELETE tombstones never arrive on the cursorless read this connector performs — a
    /// full walk of a real account returned 1395 edges, every one an UPSERT — leaving absence from
    /// a read as the only evidence, and only once the read reached the end of the diary.
    /// An account whose history outgrows the page budget stops propagating deletions.
    /// <para>
    /// Pages run by last change, so an entry on a page not yet read that the person edits meanwhile moves
    /// ahead of the pages already read, and the read never mentions it. An entry is therefore withdrawn only
    /// when a second read of the whole diary does not mention it either.
    /// </para>
    /// <para>
    /// A missing entry can be one that came unreadable (<see cref="DiaryRead.Unreadable"/>), so a read with such an
    /// entry withdraws nothing. It counts as done all the same: an account that always has one would otherwise read
    /// its whole diary at every sync.
    /// </para>
    /// </remarks>
    /// <returns>Whether nothing is left to withdraw; false when a read or the withdrawal failed.</returns>
    private async Task<bool> WithdrawDeletedEntriesAsync(
        MyFitnessPalConnectorConfiguration config,
        MyFitnessPalClock clock,
        DiaryRead read,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        if (read is not { CoversDiary: true, Unreadable: 0 })
        {
            _logger.LogDebug(
                "[{ConnectorSource}] Skipping deletion reconciliation: the read is no proof that an entry is gone",
                ConnectorSource);
            return true;
        }

        var store = Publisher!.Metadata;
        var present = read.Present.ToHashSet(StringComparer.Ordinal);
        var missing = await store.FindMissingConnectorFoodEntriesAsync(
            present, from, to, ConnectorSource, cancellationToken);
        if (missing is null or { Count: 0 })
            return missing is not null;

        DiaryRead? second = null;
        try
        {
            second = await FetchDiaryAsync(config, clock, from, walkToEnd: true, cancellationToken);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            // The first read is stored, so this does not fail the run.
            _logger.LogWarning(ex, "[{ConnectorSource}] The second read of the diary failed", ConnectorSource);
        }

        if (second is not { CoversDiary: true })
        {
            _logger.LogWarning(
                "[{ConnectorSource}] Withdrew nothing: the second read did not confirm {Count} missing food entries",
                ConnectorSource, missing.Count);
            return false;
        }

        if (second.Unreadable > 0)
        {
            _logger.LogWarning(
                "[{ConnectorSource}] Withdrew nothing: the second read has an unreadable entry, and {Count} food entries are missing",
                ConnectorSource, missing.Count);
            return true;
        }

        present.UnionWith(second.Present);
        return await store.ReconcileConnectorFoodEntriesAsync(
            present, from, to, ConnectorSource, WriteOrigin.Live, cancellationToken) is not null;
    }

    /// <summary>
    /// The stored meal names of the entries that the diary now has on another day, one that overlaps the window, with
    /// no time. Asks only for those that have no meal name either, and those whose meal hour is outside the window.
    /// On its stored day such an entry keeps its time, which can be better than the hour of its name.
    /// </summary>
    private async Task<Dictionary<string, string>> StoredMealNamesOfMovedAsync(
        List<MfpFoodDiaryEntryNode> entries,
        MyFitnessPalClock clock,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyDictionary<string, string> mealNames,
        CancellationToken cancellationToken)
    {
        var days = entries
            .Select(e => (Entry: e, Date: ParseEntryDate(e.Date)!.Value))
            .Where(e => clock.Overlaps(e.Date, from, to) && NeedsTheStoredDay(e.Entry, e.Date))
            .ToDictionary(e => e.Entry.Id, e => e.Date, StringComparer.Ordinal);
        if (days.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return [];

        var stored = await publisher.Metadata.GetFoodEntriesByIdAsync(days.Keys, ConnectorSource, cancellationToken);
        return stored
            .Where(e => !IsOnDay(clock, days[e.ExternalEntryId], e.ConsumedAt))
            .ToDictionary(e => e.ExternalEntryId, e => e.MealName, StringComparer.Ordinal);

        bool NeedsTheStoredDay(MfpFoodDiaryEntryNode entry, DateOnly date)
        {
            var mealName = mealNames.GetValueOrDefault(entry.Id);
            var (at, isInferred) = MyFitnessPalFoodEntryMapper.ResolveConsumedAt(entry, date, mealName, clock);
            return isInferred && (mealName is null || at < from || at > to);
        }
    }

    private static bool IsOnDay(MyFitnessPalClock clock, DateOnly date, DateTimeOffset at) => clock.Overlaps(date, at, at);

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
    /// <param name="stored">
    /// The stored entries that are to be corrected, or null for every entry read: a day that holds none is not asked
    /// for. The other entries of a day that is are still reconciled with it, since the day's totals cover them.
    /// </param>
    private async Task<IReadOnlyDictionary<string, string>> ResolveMealNamesAsync(
        List<MfpFoodDiaryEntryNode> entries,
        MyFitnessPalClock clock,
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyDictionary<string, StoredFoodEntry>? stored,
        CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, string>();

        var days = entries
            .Where(e => ParseEntryDate(e.Date) is { } date && clock.Overlaps(date, from, to))
            .GroupBy(e => e.Date!)
            .Where(day => stored is null || day.Any(e => stored.ContainsKey(e.Id)))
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

            if (parsed?.Items is not { } items || items.Contains(null))
            {
                _logger.LogWarning("MyFitnessPal diary for {Date} has no readable items", date);
                return null;
            }

            return items
                .OfType<MfpDiaryItem>()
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
            _logger.LogError(
                "MyFitnessPal GraphQL returned HTTP {StatusCode}: {ResponseBody}",
                (int)response.StatusCode,
                ColumnText.Fit(body, 500));
            throw Refused(response.StatusCode);
        }

        var parsed = JsonSerializer.Deserialize<MfpGraphQlResponse<MfpBatchSyncData>>(body);

        if (parsed?.Errors is { Count: > 0 } errors)
        {
            _logger.LogError(
                "MyFitnessPal GraphQL returned errors: {Errors}",
                string.Join("; ", errors.Select(e => e.Message)));

            // GraphQL can carry a refusal in a 200 answer.
            if (parsed.Data?.BatchSync is null && errors.Exists(e => e.RefusesSession))
                throw Refused(HttpStatusCode.Unauthorized);

            return null;
        }

        var connection = parsed?.Data?.BatchSync?.FoodDiaryEntryConnection;
        if (connection is null or { FoodDiaryEntryEdges: not null })
            return connection;

        // A page left out here would read as entries the person deleted (WithdrawDeletedEntriesAsync).
        _logger.LogError("MyFitnessPal GraphQL returned a diary page with no list of entries");
        return null;

        // Drops the cached token on a 401, so the next sync signs in again. Without this a token the
        // server has already rejected stays cached for its full nominal lifetime. A 403 here is more
        // likely a WAF block, and re-minting a good token every cycle risks MyFitnessPal
        // rate-limiting the login itself.
        HttpRequestException Refused(HttpStatusCode status)
        {
            if (status == HttpStatusCode.Unauthorized)
                TokenProvider.InvalidateToken();

            return new HttpRequestException($"MyFitnessPal GraphQL returned HTTP {(int)status}", null, status);
        }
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
    /// Writes back the values MyFitnessPal rotates or derives.
    /// </summary>
    private async Task PersistSecretsIfChangedAsync(
        MyFitnessPalConnectorConfiguration config,
        CancellationToken cancellationToken)
    {
        // The derived user id is kept in the secrets document: MergeSecretsAsync merges, whereas
        // writing configuration back from a background sync would replace the document the user
        // edits.
        var updates = new Dictionary<string, string?>(
            AccountBoundRefreshToken.Updates("refreshToken", config.RefreshToken, config.Username))
        {
            ["userId"] = config.UserId,
        };

        if (await _configService.TryPersistSecretsAsync(config, updates, _logger, cancellationToken))
            _logger.LogInformation("[{ConnectorSource}] Persisted updated connector state", ConnectorSource);
    }

}
