using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Health;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.GoogleHealth.Services;

public sealed class GoogleHealthConnectorService(
    HttpClient httpClient,
    IConnectorServerResolver<GoogleHealthConnectorConfiguration> serverResolver,
    GoogleHealthClient google,
    GoogleHealthSessionStore sessions,
    [FromKeyedServices(GoogleHealthServiceKeys.Writer)] IGoogleHealthReadingWriter writer,
    IGoogleHealthSyncCoordinator coordinator,
    [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService connectorConfigurations,
    ITenantAccessor tenantAccessor,
    IConnectorConfigurationLoader<GoogleHealthConnectorConfiguration> configurationLoader,
    ILogger<GoogleHealthConnectorService> logger,
    IRetryDelayStrategy retryDelayStrategy,
    TimeProvider timeProvider,
    IConnectorPublisher? publisher = null)
    : BaseConnectorService<GoogleHealthConnectorConfiguration>(
        httpClient, serverResolver, logger, retryDelayStrategy, timeProvider, publisher)
{
    public const string ConnectorName = "GoogleHealth";

    public override string ServiceName => ServiceNames.GoogleHealthConnector;

    // Matches GoogleHealthService.ValidateOptions' floor for an explicit ImportFrom.
    private static readonly DateTimeOffset EarliestSupportedDate = new(GoogleHealthState.EarliestSupportedDate);

    protected override DateTime? HistoryStart(GoogleHealthConnectorConfiguration config) =>
        GoogleHealthState.EarliestSupportedDate;

    /// <summary>
    ///     Persisted backfill progress: <see cref="CursorDate"/> is the oldest UTC day already
    ///     imported (null before the very first sync), <see cref="FloorDate"/> is the oldest day the
    ///     backfill is aiming for.
    /// </summary>
    private readonly record struct BackfillState(DateTimeOffset? CursorDate, DateTimeOffset FloorDate, int? ChunkDays)
    {
        public bool Complete => GoogleHealthState.BackfillComplete(CursorDate?.UtcDateTime, FloorDate.UtcDateTime);
    }

    private readonly record struct GoogleHealthSyncWindow(DateTimeOffset From, DateTimeOffset To, bool IsBackfillDay, bool IsManaged);

    /// <summary>
    ///     Resolves the next historical calendar-month window. The live window is processed
    ///     separately on every managed sync, before this backfill window. Caller-supplied windows
    ///     are completed in full without touching backfill state; reconciliation splits oversized
    ///     windows as needed. A range arrives with its lower bound resolved (<see cref="HistoryStart"/>);
    ///     an explicit lower bound with no end runs to now.
    /// </summary>
    private async Task<GoogleHealthSyncWindow> ResolveWindowAsync(
        SyncRequest request, GoogleHealthConnectorConfiguration config, DateTimeOffset now, CancellationToken ct)
    {
        var today = new DateTimeOffset(DateTime.SpecifyKind(now.UtcDateTime.Date, DateTimeKind.Utc));
        if (request.From is { } requestedFrom)
        {
            var explicitTo = request.To is { } requestedTo
                ? new DateTimeOffset(DateTime.SpecifyKind(requestedTo, DateTimeKind.Utc))
                : now;
            var explicitFrom = new DateTimeOffset(DateTime.SpecifyKind(requestedFrom, DateTimeKind.Utc));
            return new GoogleHealthSyncWindow(explicitFrom, explicitTo, IsBackfillDay: false, IsManaged: false);
        }

        var state = await LoadBackfillStateAsync(ct);
        if (state.CursorDate is null)
        {
            var floor = ComputeBackfillFloor(config, today);
            state = new BackfillState(today, floor, state.ChunkDays);
        }
        if (state.Complete)
            return new GoogleHealthSyncWindow(today, today, IsBackfillDay: false, IsManaged: true);

        var cursor = state.CursorDate!.Value;
        var monthStart = new DateTimeOffset(cursor.Year, cursor.Month, 1, 0, 0, 0, TimeSpan.Zero);
        if (monthStart == cursor) monthStart = monthStart.AddMonths(-1);
        var from = state.ChunkDays is { } chunkDays
            ? cursor.AddDays(-chunkDays)
            : monthStart;
        from = TimeBounds.Later(from, monthStart);
        from = TimeBounds.Later(from, state.FloorDate);
        return new GoogleHealthSyncWindow(from, cursor, IsBackfillDay: true, IsManaged: true);
    }

    /// <summary>
    ///     Advances the persisted backfill state after a successful sync. Returns true only the run
    ///     that first reaches the floor, so the one-time explicit <see cref="GoogleHealthConnectorConfiguration.ImportFrom"/>
    ///     is consumed once the whole requested history has actually landed, not after a single call.
    /// </summary>
    private async Task<bool> AdvanceBackfillStateAsync(
        GoogleHealthSyncWindow window, GoogleHealthConnectorConfiguration config, CancellationToken ct)
    {
        var state = await LoadBackfillStateAsync(ct);
        if (state.CursorDate is null)
        {
            var today = window.To;
            var floor = ComputeBackfillFloor(config, today);
            state = new BackfillState(today, floor, state.ChunkDays);
            if (!window.IsBackfillDay)
            {
                await SaveBackfillStateAsync(state, ct);
                return state.Complete;
            }
        }
        if (window.IsBackfillDay)
        {
            var monthStart = new DateTimeOffset(window.To.Year, window.To.Month, 1, 0, 0, 0, TimeSpan.Zero);
            if (monthStart == window.To) monthStart = monthStart.AddMonths(-1);
            var completedMonth = window.From <= monthStart;
            var advanced = state with
            {
                CursorDate = window.From,
                ChunkDays = completedMonth ? null : state.ChunkDays
            };
            await SaveBackfillStateAsync(advanced, ct);
            return advanced.Complete && !state.Complete;
        }
        return false;
    }

    private async Task<DateTimeOffset> LiveFromAsync(DateTimeOffset now, CancellationToken ct)
    {
        var watermark = await LoadWatermarkAsync(ct);
        var from = watermark is { } lastSyncedTo
            ? new DateTimeOffset(DateTime.SpecifyKind(lastSyncedTo, DateTimeKind.Utc)).AddMinutes(-5)
            : FirstLiveFrom(now);
        // Minute-based heart-rate IDs must be recomputed from the entire overlapping minute.
        return new DateTimeOffset(from.Ticks - from.Ticks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
    }

    /// <summary>Where the live sync starts with no resume point. The historical import covers the days before.</summary>
    private static DateTimeOffset FirstLiveFrom(DateTimeOffset now) => new(now.UtcDateTime.Date, TimeSpan.Zero);

    /// <summary>
    /// How often a live sync reads the heart rates, steps and weights of the last days again, and so how long one that
    /// a device uploaded late can wait. They are thousands of points a day, so not every sync reads them.
    /// </summary>
    internal static readonly TimeSpan LookBackInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Where a live sync reads each of <paramref name="active"/> from. The live position is the time of the last sync,
    /// not of what it found, and a tracker can upload a night hours after it ended. A person types a log, and can
    /// backdate, change or delete it after the sync that read it. So a live sync reads again from UTC midnight two days
    /// back, which holds the current and the previous local day in every offset: the logs and the nights every time, the
    /// other types once per <see cref="LookBackInterval"/>. A backfill month reads each type only up to here, so a day is
    /// read once per sync.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, DateTimeOffset>> LiveStartsAsync(
        string[] active, DateTimeOffset liveFrom, DateTimeOffset now, CancellationToken ct)
    {
        var trailing = TimeBounds.Earlier(liveFrom, new DateTimeOffset(now.UtcDateTime.Date.AddDays(-2), TimeSpan.Zero));
        var looksBack = false;
        if (active.Any(type => !ReadsLastDaysEveryTime(type)))
        {
            looksBack = FullWalkSchedule.IsDue(
                await ResumeStampAsync(GoogleHealthState.LookedBackAt, ct), LookBackInterval, now);
            // Recorded before the read, so one that fails does not fail the next sync too.
            if (looksBack)
                await SetResumeStampAsync(GoogleHealthState.LookedBackAt, now.UtcDateTime, ct);
        }

        return active.ToDictionary(
            type => type, type => looksBack || ReadsLastDaysEveryTime(type) ? trailing : liveFrom, StringComparer.Ordinal);
    }

    private async Task<IReadOnlyDictionary<string, string>> NightsReadAsync(CancellationToken ct) =>
        await ReadStateBestEffortAsync(
            "read which nights are stored; writing them again", (Dictionary<string, string>?)null,
            () => VendorStateAsync<Dictionary<string, string>>(GoogleHealthState.NightsRead, ct), ct) ?? [];

    private static string HashOf(SleepSession night) => HashUtils.Sha256Hex(JsonSerializer.Serialize(night));

    private static bool ReadsLastDaysEveryTime(string type) => type == "sleep" || IsLog(type);

    private static bool IsLog(string type) => type is "nutrition-log" or "hydration-log";

    private static DateTimeOffset ComputeBackfillFloor(GoogleHealthConnectorConfiguration config, DateTimeOffset today) =>
        string.IsNullOrWhiteSpace(config.ImportFrom)
            ? today.AddDays(-config.HistoryDays)
            : new DateTimeOffset(DateTime.SpecifyKind(
                DateTimeOffset.Parse(config.ImportFrom, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime.Date,
                DateTimeKind.Utc));

    private async Task<BackfillState> LoadBackfillStateAsync(CancellationToken ct) =>
        new(
            AsOffset(await ResumeStampAsync(GoogleHealthState.BackfillCursor, ct)),
            AsOffset(await ResumeStampAsync(GoogleHealthState.BackfillFloor, ct)) ?? EarliestSupportedDate,
            await VendorStateAsync<int?>(GoogleHealthState.BackfillChunkDays, ct) is { } days
                ? Math.Clamp(days, 1, 31)
                : null);

    private static DateTimeOffset? AsOffset(DateTime? value) =>
        value is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null;

    /// <remarks>The range's two ends go in one write; a floor is stored only beside a cursor, which is all it bounds.</remarks>
    private async Task SaveBackfillStateAsync(BackfillState state, CancellationToken ct)
    {
        await SetResumeStampsAsync(new Dictionary<string, DateTime?>
        {
            [GoogleHealthState.BackfillCursor] = state.CursorDate?.UtcDateTime,
            [GoogleHealthState.BackfillFloor] = state.CursorDate is null ? null : state.FloorDate.UtcDateTime
        }, ct);
        await SetVendorStateAsync(GoogleHealthState.BackfillChunkDays, state.ChunkDays, ct);
    }

    private async Task TryReduceBackfillWindowAsync(GoogleHealthSyncWindow window)
    {
        var days = Math.Max(1, (int)Math.Ceiling((window.To - window.From).TotalDays / 2));
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30), Clock);
        if (await WriteStateBestEffortAsync(
                $"persist a smaller Google Health retry window for {window.From:O} to {window.To:O}",
                () => SetVendorStateAsync<int?>(GoogleHealthState.BackfillChunkDays, days, cleanup.Token),
                CancellationToken.None))
            logger.LogWarning(
                "Google Health historical window {From} to {To} did not complete; retrying with at most {ChunkDays} day(s)",
                window.From, window.To, days);
    }

    /// <summary>The resume point, or null when none is stored or the stored one is past <see cref="DeviceClockSkew.LatestCredible"/>.</summary>
    /// <remarks>
    ///     The resume state does not tell how far the live sync had come before a point past now replaced its own. The historical
    ///     import is not started again to cover those days: it would bring back what a purge keeps out.
    /// </remarks>
    private async Task<DateTime?> LoadWatermarkAsync(CancellationToken ct)
    {
        if (AsOffset(await ResumeStampAsync(GoogleHealthState.LastSyncedTo, ct))?.UtcDateTime is not { } stored)
            return null;
        if (stored <= DeviceClockSkew.LatestCredible(Clock.GetUtcNow().UtcDateTime))
            return stored;

        logger.LogWarning(
            "The stored Google Health resume point {LastSyncedTo:O} is in the future and is not used; the days before today can be missing until their range is synced",
            stored);
        return null;
    }

    /// <summary>
    ///     Moves the resume point to the end of a window that was read, and no later than <paramref name="now"/>.
    ///     It stays where it is for a window that ends before it, which would make every later live sync read
    ///     again what lies between, and for one that starts after it, which leaves unread what lies between.
    /// </summary>
    private async Task PersistWatermarkAsync(
        DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, CancellationToken ct)
    {
        var reached = TimeBounds.Earlier(to, now).UtcDateTime;
        var point = await LoadWatermarkAsync(ct) ?? FirstLiveFrom(now).UtcDateTime;
        if (point >= reached || from.UtcDateTime > point)
            return;
        await SetResumeStampAsync(GoogleHealthState.LastSyncedTo, reached, ct);
    }

    protected override async Task<SyncResult> PerformSyncInternalAsync(
        SyncRequest request,
        GoogleHealthConnectorConfiguration config,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult();
        var tenantId = tenantAccessor.TenantId;
        await using var reader = await coordinator.WatchReadsAsync(tenantId, cancellationToken);
        cancellationToken = reader.Token;
        await using var gate = await coordinator.AcquireAsync(tenantId, cancellationToken);
        try
        {
            config = await configurationLoader.LoadForTenantAsync(cancellationToken);
            if (!config.Enabled) return Complete(result);
            var selected = ResolveActiveTypes(request, config)
                .Select(type => GoogleHealthClient.TryGetDataType(type, out var dataType)
                    ? dataType
                    : throw new GoogleHealthException("unsupported_type"))
                .ToArray();
            if (config.PreviewOnly || selected.Length == 0)
            {
                return Complete(result);
            }

            await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.RefreshingSession);
            var session = await sessions.RefreshAsync(config, force: false, cancellationToken);
            await SignedInAsync(config, cancellationToken);
            var active = selected
                .Where(type => session.Scopes.Contains(GoogleHealthClient.ScopeFor(type), StringComparer.Ordinal))
                .ToArray();
            if (active.Length == 0)
                throw new GoogleHealthException("permission_denied", stage: "scope_validation");
            var missingConsent = selected.Except(active, StringComparer.Ordinal).ToArray();
            // A type the grant lacks access to does not hold progress back: the sign-in that adds the
            // access starts the history and live position again (GoogleHealthService).
            var coversConfiguredTypes = ResolveActiveTypes(new SyncRequest(), config)
                .All(type => GoogleHealthClient.TryGetDataType(type, out var name) &&
                             (active.Contains(name, StringComparer.Ordinal) ||
                              !session.Scopes.Contains(GoogleHealthClient.ScopeFor(name), StringComparer.Ordinal)));

            var now = Clock.GetUtcNow();
            var window = await ResolveWindowAsync(request, config, now, cancellationToken);
            await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.Reading, completedDataTypes: 0, totalDataTypes: active.Length);

            if (!window.IsManaged)
            {
                // A night this read withdraws and the next live sync finds again must be written.
                if (active.Contains("sleep"))
                    await SetVendorStateAsync<Dictionary<string, string>>(GoogleHealthState.NightsRead, null, cancellationToken);
                logger.LogInformation(
                    "Starting explicitly bounded Google Health sync for tenant {TenantId} from {From} to {To}. Active data types: {ActiveDataTypes}",
                    tenantId, window.From, window.To, string.Join(',', active));
                await ReadWithRefreshAsync(
                    config, session.AccessToken!, active, window.From, window.To, tenantId, result, WriteOrigin.Backfill, cancellationToken);
                if (coversConfiguredTypes)
                    await PersistWatermarkAsync(window.From, window.To, now, cancellationToken);
                return await CompleteAsync(result, missingConsent, cancellationToken);
            }

            var liveFrom = await LiveFromAsync(now, cancellationToken);
            logger.LogInformation(
                "Starting live Google Health sync for tenant {TenantId} from {From} to {To}. Active data types: {ActiveDataTypes}",
                tenantId, liveFrom, now, string.Join(',', active));
            var liveStarts = await LiveStartsAsync(active, liveFrom, now, cancellationToken);
            var accessToken = await ReadWithRefreshAsync(
                config, session.AccessToken!, active, liveFrom, now, tenantId, result, WriteOrigin.Live, cancellationToken,
                startOf: liveStarts);
            if (coversConfiguredTypes)
                await PersistWatermarkAsync(liveFrom, now, now, cancellationToken);

            if (window.IsBackfillDay && window.From < window.To)
            {
                logger.LogInformation(
                    "Starting historical Google Health month for tenant {TenantId} from {From} to {To}. Active data types: {ActiveDataTypes}",
                    tenantId, window.From, window.To, string.Join(',', active));
                try
                {
                    await ReadWithRefreshAsync(
                        config, accessToken, active, window.From, window.To, tenantId, result, WriteOrigin.Backfill, cancellationToken,
                        endOf: liveStarts);
                }
                catch (OutboundRefusedException ex) when (ex.IsFinal)
                {
                    TrackRefusedRequest(ex, "The historical read");
                    return Complete(result);
                }
                catch (OperationCanceledException ex) when (!CallerCancellation.IsTimeout(ex, cancellationToken))
                {
                    await TryReduceBackfillWindowAsync(window);
                    throw;
                }
                catch (GoogleHealthException ex) when (ex.Code is
                    "history_too_large" or "rate_limited" or "google_unavailable" or "internal_sync_native_write")
                {
                    await TryReduceBackfillWindowAsync(window);
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException
                                           && !ConnectorFaults.IsFinalRefusal(ex))
                {
                    await TryReduceBackfillWindowAsync(window);
                    throw;
                }
            }
            if (coversConfiguredTypes)
            {
                var justCompletedBackfill = await AdvanceBackfillStateAsync(window, config, cancellationToken);
                if (justCompletedBackfill && !string.IsNullOrWhiteSpace(config.ImportFrom))
                    await ConsumeImportFromAsync(cancellationToken);
            }
            return await CompleteAsync(result, missingConsent, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!CallerCancellation.IsTimeout(ex, cancellationToken))
        {
            logger.LogInformation("Google Health import was cancelled for tenant {TenantId}", tenantId);
            throw;
        }
        catch (Exception ex) when (ex is GoogleHealthException or HttpRequestException or JsonException or TaskCanceledException
                                   && !ConnectorFaults.IsFinalRefusal(ex))
        {
            var error = ex as GoogleHealthException ?? new GoogleHealthException(
                ex is JsonException ? "invalid_google_response" : "google_unavailable",
                stage: ex is JsonException ? "response_parse" : "network");
            LogFailure(ex, error, tenantId);
            if (error.RequiresReconnect)
                await sessions.ClearRefusedAsync(config, revoke: error.Code == "client_changed", cancellationToken);
            return await FailAsync(
                result, error.Code, error.DataType is null ? null : [error.DataType], cancellationToken);
        }
        catch (Exception ex) when (!ConnectorFaults.IsFinalRefusal(ex))
        {
            var diagnosticId = Guid.NewGuid().ToString("N")[..12];
            logger.LogError(ex,
                "Unexpected Google Health import failure for tenant {TenantId}; diagnostic {DiagnosticId}. Message: {ExceptionMessage}",
                tenantId, diagnosticId, ex.Message);
            return await FailAsync(result, "internal_sync", dataTypes: null, cancellationToken);
        }
        finally
        {
            await coordinator.CompleteScheduledAsync(tenantId);
        }
    }

    private async Task<string> ReadWithRefreshAsync(
            GoogleHealthConnectorConfiguration config,
            string accessToken,
            string[] active,
            DateTimeOffset from,
            DateTimeOffset to,
            Guid tenantId,
            SyncResult result,
            WriteOrigin origin,
            CancellationToken ct,
            IReadOnlyDictionary<string, DateTimeOffset>? startOf = null,
            IReadOnlyDictionary<string, DateTimeOffset>? endOf = null)
    {
        var previousCounts = result.ItemsSynced.ToDictionary();
        try
        {
            return await sessions.WithAccessTokenAsync(config, accessToken, async token =>
            {
                await ReadOnceAsync(config, token, active, from, to, tenantId, result, origin, ct, startOf, endOf);
                return token;
            }, ct, async () =>
            {
                logger.LogInformation(
                    "Google Health access token was rejected for tenant {TenantId}; refreshing once",
                    tenantId);
                await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.RefreshingSession);
                RestoreCounts();
            });
        }
        catch (GoogleHealthException error) when (error.Code == "history_too_large" &&
            error.Stage?.StartsWith("native_reconciliation", StringComparison.Ordinal) == true &&
            to - from > TimeSpan.FromDays(1))
        {
            var middle = new DateTimeOffset((from + (to - from) / 2).UtcDateTime.Date, TimeSpan.Zero);
            if (middle <= from) middle = new DateTimeOffset(from.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
            RestoreCounts();
            var token = await ReadWithRefreshAsync(config, accessToken, active, from, middle, tenantId, result, origin, ct, startOf, endOf);
            return await ReadWithRefreshAsync(config, token, active, middle, to, tenantId, result, origin, ct, endOf: endOf);
        }

        void RestoreCounts()
        {
            result.ItemsSynced.Clear();
            foreach (var (type, count) in previousCounts) result.ItemsSynced[type] = count;
        }
    }

    private async Task ReadOnceAsync(
            GoogleHealthConnectorConfiguration config,
            string accessToken,
            string[] active,
            DateTimeOffset from,
            DateTimeOffset to,
            Guid tenantId,
            SyncResult result,
            WriteOrigin origin,
            CancellationToken ct,
            IReadOnlyDictionary<string, DateTimeOffset>? startOf = null,
            IReadOnlyDictionary<string, DateTimeOffset>? endOf = null)
    {
        foreach (var type in active)
            result.ItemsSynced.TryAdd(GoogleHealthClient.TryGetSyncDataType(type, out var dataType)
                ? dataType
                : throw new GoogleHealthException("unsupported_type"), 0);
        for (var index = 0; index < active.Length; index++)
        {
            var type = active[index];
            var typeFrom = startOf is null ? from : startOf[type];
            var typeTo = endOf is null ? to : TimeBounds.Earlier(to, endOf[type]);
            if (typeFrom >= typeTo)
            {
                await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.Reading, type, index + 1, active.Length, 0);
                continue;
            }
            var reconciliationRun = Guid.Empty;
            var stage = "native_reconciliation_begin";

            // The points a look back reads again are thousands that are stored already, so they are not announced as new.
            async Task WriteReadingsAsync(IReadOnlyCollection<GoogleHealthReading> readings)
            {
                var again = IsLog(type) ? [] : readings.Where(reading => reading.Mills < from.ToUnixTimeMilliseconds()).ToArray();
                if (again.Length > 0)
                    await writer.WriteAsync(again, [], config.BatchSize, WriteOrigin.Backfill, ct);
                await writer.WriteAsync([.. readings.Except(again)], [], config.BatchSize, origin, ct);
            }

            try
            {
                reconciliationRun = await writer.BeginReconciliationAsync([type], typeFrom, typeTo, ct);
                stage = "google_read";
                await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.Reading, type, index, active.Length, 0);
                var progressAt = Clock.GetTimestamp();
                var pagesRead = 0;
                var unreadable = new UnreadableLogs();
                async Task PageRead(int pages)
                {
                    pagesRead = pages;
                    // Progress uses database sessions; publish at most once per two seconds,
                    // while phase transitions below always publish the final page count.
                    if (Clock.GetElapsedTime(progressAt) < TimeSpan.FromSeconds(2)) return;
                    await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.Reading, type, index, active.Length, pages);
                    progressAt = Clock.GetTimestamp();
                }
                // Kept only for the live window, which every live sync reads again.
                var nightsBefore = type == "sleep" && startOf is not null
                    ? await NightsReadAsync(ct)
                    : null;
                var nights = new Dictionary<string, string>(StringComparer.Ordinal);
                if (type == "sleep")
                    await foreach (var page in google.ReadSleepPagesAsync(accessToken, typeFrom, typeTo, ct, PageRead))
                    {
                        var unique = page.Where(session => !string.IsNullOrWhiteSpace(session.OriginalId))
                            .DistinctBy(session => session.OriginalId, StringComparer.Ordinal).ToArray();
                        stage = "native_reconciliation_stage";
                        await writer.StageReconciliationIdsAsync(
                            reconciliationRun, type,
                            unique.Select(session => session.OriginalId!).ToArray(), ct);
                        stage = "native_write";
                        var changed = nightsBefore is null
                            ? unique
                            : unique.Where(night => nightsBefore.GetValueOrDefault(night.OriginalId!) != HashOf(night)).ToArray();
                        await writer.WriteAsync([], changed, config.BatchSize, origin, ct);
                        foreach (var night in unique)
                            nights[night.OriginalId!] = HashOf(night);
                        result.ItemsSynced[SyncDataType.Sleep] =
                            result.ItemsSynced.GetValueOrDefault(SyncDataType.Sleep) + changed.Length;
                    }
                else if (type == "nutrition-log")
                    await foreach (var page in google.ReadNutritionPagesAsync(accessToken, typeFrom, typeTo, ct, PageRead, unreadable))
                    {
                        var unique = page.DistinctBy(GoogleHealthClient.NutritionKey, StringComparer.Ordinal).ToArray();
                        stage = "native_reconciliation_stage";
                        var keys = unique.Select(GoogleHealthClient.NutritionKey).ToArray();
                        await writer.StageReconciliationIdsAsync(reconciliationRun, type, keys, ct);
                        Array.ForEach(keys, Unread.AddRead);
                        stage = "native_write";
                        // The form is read again for each page: a save in another process may have changed it
                        // since the sync began, and the pass after the read removes what an earlier page wrote.
                        var form = await configurationLoader.LoadForTenantAsync(ct);
                        await writer.WriteNutritionAsync(unique, form.NutritionAsCarbs, form.NutritionToLoops, origin, ct);
                        AddCount(result, type, unique.Length);
                    }
                else if (type == "heart-rate")
                {
                    // Per-page staging enforces the reconciliation cap before the minute
                    // accumulator grows, including when live catch-up spans years.
                    var buckets = new Dictionary<long, HeartRateBucket>();
                    await foreach (var page in google.ReadPagesAsync(accessToken, type, typeFrom, typeTo, ct, PageRead))
                    {
                        var pageBuckets = new Dictionary<long, HeartRateBucket>();
                        AddHeartRateBuckets(pageBuckets, page);
                        stage = "native_reconciliation_stage";
                        await writer.StageReconciliationIdsAsync(
                            reconciliationRun, type,
                            MaterializeHeartRateBuckets(pageBuckets).Select(GoogleHealthClient.Key).ToArray(), ct);
                        AddHeartRateBuckets(buckets, page);
                    }
                    var unique = MaterializeHeartRateBuckets(buckets);
                    stage = "native_write";
                    await WriteReadingsAsync(unique);
                    AddCount(result, type, unique.Count);
                }
                else
                    await foreach (var page in google.ReadPagesAsync(accessToken, type, typeFrom, typeTo, ct, PageRead, unreadable))
                    {
                        var unique = page.DistinctBy(GoogleHealthClient.Key, StringComparer.Ordinal).ToArray();
                        stage = "native_reconciliation_stage";
                        var keys = unique.Select(GoogleHealthClient.Key).ToArray();
                        await writer.StageReconciliationIdsAsync(reconciliationRun, type, keys, ct);
                        if (IsLog(type))
                            Array.ForEach(keys, Unread.AddRead);
                        stage = "native_write";
                        await WriteReadingsAsync(unique);
                        AddCount(result, type, unique.Length);
                    }
                if (unreadable.Keys.Count > 0)
                {
                    stage = "native_reconciliation_stage";
                    await writer.StageReconciliationIdsAsync(reconciliationRun, type, [.. unreadable.Keys], ct);
                }
                foreach (var log in unreadable.Records)
                    Unread.AddLeftOut(log);
                await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.Integrating, type, index, active.Length, pagesRead);
                stage = "native_reconciliation_complete";
                await writer.CompleteReconciliationAsync(reconciliationRun, ct);
                if (nightsBefore is not null)
                    await WriteStateBestEffortAsync(
                        "keep which nights were read",
                        () => SetVendorStateAsync(GoogleHealthState.NightsRead, nights, ct), ct);
                if (type == "nutrition-log")
                {
                    stage = "native_write";
                    var form = await configurationLoader.LoadForTenantAsync(ct);
                    await writer.EnforceNutritionFormAsync(form.NutritionAsCarbs, form.NutritionToLoops, ct);
                }
                await coordinator.ReportAsync(tenantId, GoogleHealthSyncPhase.Reading, type, index + 1, active.Length);
            }
            catch (Exception ex)
            {
                if (reconciliationRun != Guid.Empty)
                {
                    logger.LogWarning(
                        ex, "Google Health sync of {DataType} failed at {Stage}; discarding reconciliation run {RunId}",
                        type, stage, reconciliationRun);
                    await DiscardReconciliationRunAsync(reconciliationRun);
                }

                // Provider failures already carry their safe public code. Anything else is a
                // local failure (usually PostgreSQL/reconciliation) and must retain its stage and
                // data type instead of being flattened to an unhelpful generic internal_sync.
                if (ex is GoogleHealthException or OperationCanceledException || ConnectorFaults.IsFinalRefusal(ex))
                    throw;
                // Only the read sends requests, whatever stage the page before it left: the writer raises a
                // lost database as a ConnectorStoreUnavailableException.
                if (ex is HttpRequestException)
                    throw new GoogleHealthException(
                        "google_unavailable", stage: "google_read", dataType: type, innerException: ex);
                var code = stage.StartsWith("native_", StringComparison.Ordinal)
                    ? "internal_sync_native_write"
                    : "internal_sync";
                throw new GoogleHealthException(
                    code,
                    stage: stage,
                    dataType: type,
                    providerReason: (ex is ConnectorStoreUnavailableException { InnerException: { } cause } ? cause : ex).GetType().Name,
                    innerException: ex);
            }
        }
    }

    /// <summary>
    ///     Abandons a run the sync could not finish, so a store that is down or a cleanup that outlasts
    ///     its own 30 seconds leaves the failure that sent the sync here to be raised. Any other exception
    ///     is a defect and replaces it.
    /// </summary>
    private async Task DiscardReconciliationRunAsync(Guid reconciliationRun)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30), Clock);
        try
        {
            await writer.AbandonReconciliationAsync(reconciliationRun, cleanup.Token);
        }
        catch (Exception ex) when (ex is ConnectorStoreUnavailableException
            || (ex is OperationCanceledException && cleanup.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Could not discard Google Health reconciliation run {RunId}", reconciliationRun);
        }
    }

    private async Task ConsumeImportFromAsync(CancellationToken ct)
    {
        var stored = await connectorConfigurations.GetConfigurationAsync(ConnectorName, ct);
        if (stored is null) return;
        using var document = JsonDocument.Parse(stored.Configuration.RootElement.GetRawText());
        var configuration = document.RootElement.Deserialize<Dictionary<string, JsonElement>>() ?? [];
        configuration["importFrom"] = JsonSerializer.SerializeToElement<string?>(null);
        using var updated = JsonSerializer.SerializeToDocument(configuration);
        await connectorConfigurations.SaveConfigurationAsync(ConnectorName, updated, ct: ct);
    }

    /// <summary>
    ///     Collapses near-continuous raw heart-rate samples into one representative average-bpm
    ///     reading per UTC minute, keyed by a stable per-minute identifier so a re-import of the same
    ///     day updates the same aggregated record instead of accumulating duplicates.
    /// </summary>
    private readonly record struct HeartRateBucket(
        GoogleHealthReading Representative,
        decimal Sum,
        int Count);

    private static void AddHeartRateBuckets(
        IDictionary<long, HeartRateBucket> buckets,
        IEnumerable<GoogleHealthReading> readings)
    {
        const long bucketMillis = 60_000L;
        foreach (var reading in readings)
        {
            var bucket = reading.Mills - (reading.Mills % bucketMillis);
            if (buckets.TryGetValue(bucket, out var existing))
            {
                buckets[bucket] = existing with
                {
                    Sum = existing.Sum + reading.Value,
                    Count = existing.Count + 1
                };
            }
            else
            {
                buckets[bucket] = new HeartRateBucket(reading, reading.Value, 1);
            }
        }
    }

    private static List<GoogleHealthReading> MaterializeHeartRateBuckets(
        IReadOnlyDictionary<long, HeartRateBucket> buckets) =>
        buckets
            .OrderBy(pair => pair.Key)
            .Select(pair =>
            {
                var (bucket, aggregate) = (pair.Key, pair.Value);
                return new GoogleHealthReading
                {
                    DataType = aggregate.Representative.DataType,
                    OriginalId = $"minute:{bucket}",
                    Mills = bucket,
                    UtcOffsetMinutes = aggregate.Representative.UtcOffsetMinutes,
                    Value = Math.Round(aggregate.Sum / aggregate.Count, MidpointRounding.AwayFromZero),
                    Unit = aggregate.Representative.Unit
                };
            })
            .ToList();

    private static void AddCount(SyncResult result, string type, int count) =>
        result.ItemsSynced[GoogleHealthClient.TryGetSyncDataType(type, out var dataType)
            ? dataType
            : throw new GoogleHealthException("unsupported_type")] =
            result.ItemsSynced.GetValueOrDefault(dataType) + count;

    private async Task<SyncResult> CompleteAsync(
        SyncResult result, IReadOnlyCollection<string> missingConsent, CancellationToken ct)
    {
        Complete(result);
        if (missingConsent.Count > 0)
        {
            result.Message = GoogleHealthErrorCode.Detail("partial_consent", missingConsent);
            result.Reason = ConnectorSyncReason.GoogleHealthPartialConsent;
            await KeepFailedTypesAsync(ConnectorSyncReason.GoogleHealthPartialConsent, missingConsent, ct);
        }
        return result;
    }

    private static SyncResult Complete(SyncResult result)
    {
        result.Success = true;
        return result;
    }

    /// <remarks>
    ///     Bounded, and takes every failure of the write: it runs while the run reports another one, which
    ///     it must neither hold up nor replace.
    /// </remarks>
    private async Task KeepFailedTypesAsync(
        ConnectorSyncReason reason, IEnumerable<string>? dataTypes, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30), Clock);
        using var write = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await SetVendorStateAsync(
                GoogleHealthState.FailedTypes, GoogleHealthFailedTypes.Of(reason, dataTypes), write.Token);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            logger.LogWarning(ex, "Could not keep the data types a Google Health failure names");
        }
    }

    private async Task<SyncResult> FailAsync(
        SyncResult result, string code, IEnumerable<string>? dataTypes, CancellationToken ct)
    {
        var detail = GoogleHealthErrorCode.Detail(code, dataTypes);
        result.Success = false;
        result.Message = detail;
        var reason = GoogleHealthErrorCode.ReasonOf(code) ?? ConnectorSyncReason.Failed;
        result.Reason = reason;
        result.Errors.Add(detail);
        await KeepFailedTypesAsync(reason, dataTypes, ct);
        return result;
    }

    private void LogFailure(Exception ex, GoogleHealthException error, Guid tenantId) => logger.LogError(ex,
        "Google Health import failed for tenant {TenantId} with code {Code} at stage {Stage} for data type {DataType}; provider status {ProviderStatus}, provider reason {ProviderReason}",
        tenantId, error.Code, error.Stage, error.DataType, error.ProviderStatus, error.ProviderReason);
}

/// <summary>The keys the Google Health connector's services are registered under.</summary>
public static class GoogleHealthServiceKeys
{
    /// <summary>
    ///     The <see cref="IGoogleHealthReadingWriter"/> the connector holds: the host's writer with a
    ///     failure of the database raised as <see cref="ConnectorStoreUnavailableException"/>.
    /// </summary>
    public const string Writer = "GoogleHealthConnectorWriter";
}

/// <summary>
/// The Google Health import codes (<c>GoogleHealthException.Code</c>) as
/// <see cref="ConnectorSyncReason"/> members, and the log detail of a failure.
/// </summary>
public static class GoogleHealthErrorCode
{
    private const string Prefix = "GoogleHealth";

    /// <returns>The member named for <paramref name="code"/>, or null when the enum has none.</returns>
    public static ConnectorSyncReason? ReasonOf(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return null;

        var name = Prefix + string.Concat(code.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
        return Enum.GetNames<ConnectorSyncReason>().Contains(name)
            ? Enum.Parse<ConnectorSyncReason>(name)
            : null;
    }

    /// <returns>The snake case code of <paramref name="reason"/>: the member's name, less the Google Health prefix.</returns>
    public static string CodeOf(ConnectorSyncReason reason)
    {
        var name = reason.ToString();
        if (name.StartsWith(Prefix, StringComparison.Ordinal))
            name = name[Prefix.Length..];
        return Regex.Replace(name, "(?<!^)([A-Z])", "_$1").ToLowerInvariant();
    }

    /// <summary>The detail a failure stores for logs: the code, then the data types it names.</summary>
    public static string Detail(string code, IEnumerable<string>? dataTypes = null)
    {
        var types = Supported(dataTypes);
        return types.Length == 0 ? code : $"{code}:{string.Join(',', types)}";
    }

    /// <returns>The data types of <paramref name="dataTypes"/> the import supports, each once.</returns>
    internal static string[] Supported(IEnumerable<string>? dataTypes) =>
        dataTypes?
            .Where(type => GoogleHealthClient.SupportedTypes.Contains(type, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
}
