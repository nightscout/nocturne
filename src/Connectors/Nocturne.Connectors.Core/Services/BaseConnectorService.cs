using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Constants;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Core.Services;

public abstract partial class BaseConnectorService<TConfig> : IConnectorService<TConfig>
    where TConfig : BaseConnectorConfiguration
{
    protected readonly HttpClient _httpClient;
    protected readonly IConnectorServerResolver<TConfig> _serverResolver;
    protected readonly ILogger _logger;
    private readonly IConnectorPublisher? _publisher;

    /// <summary>The only clock derived connectors read, so a test can drive it.</summary>
    protected TimeProvider Clock { get; }

    /// <summary>
    ///     The delay between attempts of <see cref="ExecuteWithRetryAsync{T}"/>, for a connector that
    ///     runs <see cref="ConnectorRetryLoop"/> itself.
    /// </summary>
    protected IRetryDelayStrategy RetryDelayStrategy { get; }

    /// <summary>The API publisher, or <c>null</c> when running detached (e.g. dry-run tooling).</summary>
    protected IConnectorPublisher? Publisher => _publisher;

    // Each family's latest timestamp, read once per run and shared by its catch-up and its publish origin,
    // so the catch-up and every batch and granular publish in the run agree on the pre-run value: a
    // paginated or multi-call first sync can't flip to Live mid-backfill. Reset with the run's other
    // state in RunWithProgressAsync.
    private readonly Dictionary<ResumeFamily, Task<DateTime?>> _latestTimestamps = [];

    /// <summary>The treatment points of the run that are <see cref="ITreatmentPublisher.GetMovedTreatmentPointAsync"/>'s estimate.</summary>
    private readonly HashSet<ResumeKey> _estimatedPoints = [];

    // Carried on the instance rather than through PerformSyncInternalAsync's callees so the shared
    // publish path can report without every connector threading it; set per run in RunWithProgressAsync,
    // like the timestamp memo above.
    private ISyncProgressReporter? _progressReporter;

    /// <remarks>
    ///     <paramref name="httpClient"/> is owned by IHttpClientFactory and never disposed here.
    ///     <paramref name="publisher"/> is <c>null</c> when running detached, e.g. dry-run tooling.
    /// </remarks>
    protected BaseConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<TConfig> serverResolver,
        ILogger logger,
        IRetryDelayStrategy retryDelayStrategy,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    )
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _serverResolver = serverResolver ?? throw new ArgumentNullException(nameof(serverResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        RetryDelayStrategy = retryDelayStrategy ?? throw new ArgumentNullException(nameof(retryDelayStrategy));
        _publisher = publisher;
        Clock = timeProvider;
    }

    /// <summary>
    ///     The data source id every record this connector imports is stored under, and that its
    ///     resume watermarks are read by: the <see cref="ConnectorRegistrationAttribute.DataSourceId"/>
    ///     on <typeparamref name="TConfig"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <typeparamref name="TConfig"/> declares no data source id, so nothing the connector
    ///     stores could be found again.
    /// </exception>
    protected virtual string ConnectorSource =>
        Registration?.DataSourceId is { Length: > 0 } dataSourceId
            ? dataSourceId
            : throw new InvalidOperationException(
                $"{typeof(TConfig).Name} declares no {nameof(ConnectorRegistrationAttribute.DataSourceId)}.");

    /// <summary>
    ///     The id the connector list carries for this connector, which its progress events carry
    ///     too. A <typeparamref name="TConfig"/> with no registration is in no list and reports under
    ///     <see cref="ConnectorSource"/>.
    /// </summary>
    private string ConnectorId => Registration?.ConnectorId ?? ConnectorSource;

    public abstract string ServiceName { get; }

    /// <summary>
    /// The data types this connector fetches, read from the <see cref="ConnectorRegistrationAttribute"/>
    /// on <typeparamref name="TConfig"/>. The attribute drives the tenant-facing toggle schema and
    /// this property drives the sync loop, so stating them separately lets a connector advertise a
    /// toggle it never acts on, or act on data the tenant has no way to turn off.
    /// </summary>
    public virtual List<SyncDataType> SupportedDataTypes => [.. Registration?.SupportedDataTypes ?? [SyncDataType.Glucose]];

    /// <remarks>
    ///     Not <see cref="ConnectorRegistrationAttribute.DeclaredOn"/>: a connector service may be
    ///     closed over a configuration carrying no registration at all, whose data types default
    ///     to glucose rather than failing.
    /// </remarks>
    private static readonly ConnectorRegistrationAttribute? Registration =
        ConnectorRegistrationAttribute.Find(typeof(TConfig));

    /// <inheritdoc />
    public virtual async Task<SyncResult> SyncDataAsync(
        SyncRequest request,
        TConfig config,
        CancellationToken cancellationToken,
        ISyncProgressReporter? progressReporter = null
    )
    {
        return await RunWithProgressAsync(
            config,
            progressReporter,
            cancellationToken,
            async () =>
            {
                _pendingReset = request.IsReset ? request : null;
                _recorrecting = request.IsRecorrection;
                using var budget = ArmBackfillBudget(request.IsCatchUp);
                if (!await EnsureAuthenticatedAsync(config, cancellationToken))
                    return AuthenticationFailedResult();

                if (SignsInBeforeSync)
                    await SignedInAsync(config, cancellationToken);

                var from = request.To is null ? request.From : request.From ?? HistoryStart(config);
                return await RunAsync(
                    from, request.To, request.DataTypes, scheduled: request.IsCatchUp, config, cancellationToken);
            });
    }

    /// <summary>
    ///     Hand-shake run once before <see cref="PerformSyncInternalAsync"/> on both entry points, with
    ///     the tenant's configuration in hand. Connectors that must authenticate before they can fetch
    ///     override this rather than an entry point, so a rejected credential still passes through
    ///     <see cref="RunWithProgressAsync"/> and produces the run's one terminal progress message.
    ///     One that does also sets <see cref="SignsInBeforeSync"/>.
    /// </summary>
    protected virtual Task<bool> EnsureAuthenticatedAsync(
        TConfig config,
        CancellationToken cancellationToken) => Task.FromResult(true);

    /// <summary>
    ///     The result of a run that never got past authentication. Carries the detail in
    ///     <see cref="SyncResult.Errors"/> and the summary in <see cref="SyncResult.Message"/>
    ///     because the terminal progress message reads the former and the tenant's sync card the latter.
    /// </summary>
    protected SyncResult AuthenticationFailedResult()
    {
        var detail = _authenticationFailureDetail ?? _requestRefusal?.Message
                     ?? $"Sign-in failed: {SignInFailure}";
        return new SyncResult
        {
            Success = false,
            Reason = SignInFailure,
            Message = detail,
            Errors = { detail },
        };
    }

    /// <summary>
    ///     Why the run's sign-in failed: the reason recorded through
    ///     <see cref="TrackFailedAuthentication"/>, or else a refused request
    ///     (<see cref="TrackRefusedRequest"/>), or else <see cref="ConnectorSyncReason.SignInUnavailable"/>.
    ///     A connector that never reached its source has no credential to fix; telling that person
    ///     their secret was rejected sends them after the wrong thing.
    /// </summary>
    protected ConnectorSyncReason SignInFailure =>
        _authenticationFailureReason
        ?? (_requestRefusal is { } refusal ? ConnectorFaults.ReasonOf(refusal) : ConnectorSyncReason.SignInUnavailable);

    /// <summary>
    ///     Runs one sync for the lifetime of <paramref name="progressReporter"/> and emits the
    ///     run's terminal progress message. Owned here rather than by each connector so every
    ///     sync reaches a terminal <see cref="SyncPhase"/> and the tenant's in-progress indicator
    ///     always resolves — including when the run never got as far as fetching data. A run
    ///     <see cref="HeaderSettingsRefusal"/> refuses does not start, and a run in which a request
    ///     was refused fails and names that refusal (<see cref="EndedByRefusalAsync"/>).
    /// </summary>
    private async Task<SyncResult> RunWithProgressAsync(
        TConfig config,
        ISyncProgressReporter? progressReporter,
        CancellationToken cancellationToken,
        Func<Task<SyncResult>> body
    )
    {
        _progressReporter = progressReporter;
        _latestTimestamps.Clear();
        _estimatedPoints.Clear();
        _resumeState = null;
        _resetCrawled = null;
        _pendingReset = null;
        _recorrecting = false;
        MovesStoredRecords = false;
        _redatedRecordTypes.Clear();
        _resumedFrom.Clear();
        _historyToCome = null;
        _boundedByCaller = false;
        _requestRefusal = null;
        _requestFailure = null;
        var skippedBefore = _publisher?.SkippedDeleted ?? 0;
        var refusedBefore = _publisher?.Refused ?? 0;
        var heldBefore = _publisher?.HeldByAnotherSource ?? 0;
        try
        {
            var keeper = UnreadKeeper;
            Unread = new UnreadRecordLog(await StandingUnreadAsync(keeper, cancellationToken));
            SyncResult result;
            try
            {
                result = HeaderSettingsRefusal(config) ?? await EndedByRefusalAsync(body);
            }
            finally
            {
                await KeepUnreadAsync(keeper);
            }

            CountUnread(result);
            result.ItemsSkipped = (_publisher?.SkippedDeleted ?? 0) - skippedBefore;
            result.ItemsRefused = (_publisher?.Refused ?? 0) - refusedBefore;
            result.ItemsHeldByAnotherSource = (_publisher?.HeldByAnotherSource ?? 0) - heldBefore;
            result.HistoryToCome = _historyToCome;
            if (result.ItemsHeldByAnotherSource > 0)
                _logger.LogWarning(
                    "[{ConnectorSource}] {Count} records were not written: a stored row of another source holds their legacy id",
                    ConnectorSource, result.ItemsHeldByAnotherSource);
            StandInFailureMessage(result);
            StandInFailureReason(result);
            await ReportSyncOutcomeAsync(result.Success, FailureMessage(result), cancellationToken);
            return result;
        }
        // A run the caller withdrew still resolves the tenant's in-progress indicator: report one
        // reasonless terminal failure under CancellationToken.None, then let the cancellation travel.
        catch (OperationCanceledException ex) when (!CallerCancellation.IsTimeout(ex, cancellationToken))
        {
            await ReportSyncOutcomeAsync(false, null, CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            await ReportSyncOutcomeAsync(false, ex.Message, cancellationToken);
            throw;
        }
        finally
        {
            _progressReporter = null;
        }
    }

    /// <summary>
    ///     The body's result, failed and naming the refusal when a request of the run was refused
    ///     (<see cref="TrackRefusedRequest"/>). What the run did before and after the refusal stands.
    /// </summary>
    private async Task<SyncResult> EndedByRefusalAsync(Func<Task<SyncResult>> body)
    {
        SyncResult result;
        try
        {
            result = await body();
        }
        catch (OutboundRefusedException ex) when (ex.IsFinal)
        {
            TrackRefusedRequest(ex, "A request");
            result = new SyncResult();
        }

        if (_requestRefusal is not { } refusal)
            return result;

        // A successful run's message describes the success, and the dialog shows only the message.
        if (result.Success)
            result.Message = refusal.Message;
        result.Success = false;
        result.Reason = ConnectorFaults.ReasonOf(refusal);
        if (!result.Errors.Contains(refusal.Message))
            result.Errors.Add(refusal.Message);

        return result;
    }

    private OutboundRefusedException? _requestRefusal;

    /// <summary>
    ///     Records a request a connector client did not send because the refusal is final
    ///     (<see cref="OutboundRefusedException.IsFinal"/>). The run then fails and names the first
    ///     one (<see cref="EndedByRefusalAsync"/>).
    /// </summary>
    protected void TrackRefusedRequest(OutboundRefusedException refusal, string operation)
    {
        _logger.LogError(
            "[{ConnectorSource}] {Operation} was not sent: {Reason}",
            ConnectorSource,
            operation,
            refusal.Message);
        _requestRefusal ??= refusal;
    }

    /// <summary>
    ///     Records <paramref name="ex"/> as a refused request when it is a final refusal
    ///     (<see cref="ConnectorFaults.IsFinalRefusal"/>). For a catch that takes more than refusals
    ///     and goes on, or reports its own failure, so the run still names the refusal.
    /// </summary>
    /// <returns>Whether <paramref name="ex"/> was a final refusal.</returns>
    protected bool TrackIfRefused(Exception ex, string operation)
    {
        if (ex is not OutboundRefusedException { IsFinal: true } refusal)
            return false;

        TrackRefusedRequest(refusal, operation);
        return true;
    }

    /// <summary>
    ///     A failed result that names the refusal of the run (<see cref="TrackRefusedRequest"/>), or
    ///     null when no request was refused. For a connector whose later requests would all meet it.
    /// </summary>
    protected SyncResult? RefusedResult() =>
        _requestRefusal is { } refusal
            ? new SyncResult
            {
                Success = false,
                Reason = ConnectorFaults.ReasonOf(refusal),
                Message = refusal.Message,
                Errors = { refusal.Message },
            }
            : null;

    /// <summary>
    ///     The result of a run whose configuration holds a
    ///     <see cref="ConnectorPropertyAttribute.SentInHeader"/> value outside
    ///     <see cref="ConnectorHeaderValue"/>, naming each such setting, or null when it holds none.
    /// </summary>
    private SyncResult? HeaderSettingsRefusal(TConfig config)
    {
        var refused = config.PropertiesNoHeaderCarries();
        if (refused.Count == 0)
            return null;

        var message = $"Not syncing: {string.Join(", ", refused)} {(refused.Count == 1 ? "has" : "have")} "
                      + $"a character that Nocturne cannot send. {ConnectorHeaderValue.Remedy}";
        _logger.LogWarning("[{ConnectorSource}] {Message}", ConnectorSource, message);

        return new SyncResult
        {
            Success = false,
            Reason = ConnectorSyncReason.SettingsNotSendable,
            Message = message,
            Errors = { message },
        };
    }

    private Task ReportSyncOutcomeAsync(bool success, string? errorMessage, CancellationToken cancellationToken) =>
        ReportSyncMessageAsync(
            success ? SyncMessageType.SyncComplete : SyncMessageType.SyncFailed,
            null, cancellationToken, errorMessage);

    /// <summary>
    ///     Gives a failed run that recorded only <see cref="SyncResult.Errors"/> a
    ///     <see cref="SyncResult.Message"/>, standing in the failure that started it.
    /// </summary>
    /// <remarks>
    ///     A caller that reads <see cref="SyncResult.Message"/> (the sync service's log line and the
    ///     result it returns) gets no text from a run that recorded its failure only in the errors.
    ///     The background service reads the joined errors first, so it is not one of those callers.
    ///     Owned here because every connector's failure paths converge on this wrapper, unlike the
    ///     per-type catch blocks that raise most of them: those sit in each connector separately and
    ///     can hold no shared rule.
    ///     A message an inner path chose stands, because <see cref="AuthenticationFailedResult"/>
    ///     and <see cref="RecordFailure"/> both summarise what the raw error text only implies; as
    ///     in the latter, the first recorded failure names the run.
    /// </remarks>
    private static void StandInFailureMessage(SyncResult result)
    {
        if (result.Success || result.Errors.Count == 0) return;

        if (string.IsNullOrWhiteSpace(result.Message))
            result.Message = result.Errors[0];
    }

    private static void StandInFailureReason(SyncResult result)
    {
        if (!result.Success)
            NameRun(result, ConnectorSyncReason.Failed);
    }

    private static string? FailureMessage(SyncResult result)
    {
        if (result.Success) return null;
        return result.Errors.Count > 0
            ? string.Join("; ", result.Errors)
            : string.IsNullOrWhiteSpace(result.Message) ? null : result.Message;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     The glucose family's resume point: the most recent stored entry (minus the catch-up
    ///     overlap), or <see cref="FirstSyncStart"/> when none is stored. Combine it with a
    ///     caller's bound through <see cref="ResumeFrom(DateTime?, DateTime?)"/> rather than
    ///     choosing between the two.
    /// </summary>
    private async Task<DateTime?> CalculateSinceTimestampAsync(TConfig config)
    {
        var latestEntryTimestamp = await LatestGlucoseTimestampAsync();

        return CalculateSinceFromTimestamp(latestEntryTimestamp, "entries", config);
    }

    /// <summary>
    ///     The treatment family's resume point: the most recent stored treatment (minus the
    ///     catch-up overlap), or <see cref="FirstSyncStart"/> when none is stored.
    /// </summary>
    private async Task<DateTime?> CalculateTreatmentSinceTimestampAsync(TConfig config)
    {
        var latestTreatmentTimestamp = await LatestTreatmentTimestampAsync();

        return CalculateSinceFromTimestamp(latestTreatmentTimestamp, "treatments", config);
    }

    /// <summary>
    ///     The device-status family's resume point: the most recent stored device status (minus the
    ///     catch-up overlap), or, when none is stored, <see cref="HistoryStart"/>: the whole history of a
    ///     source that serves it, whatever <see cref="InitialSyncFloor"/> says.
    /// </summary>
    private async Task<DateTime?> CalculateDeviceStatusCatchUpSinceAsync(TConfig config)
    {
        var latest = await LatestDeviceStatusTimestampAsync();
        return TryCalculateCatchUpSince(latest, "device status") ?? HistoryStart(config);
    }

    /// <summary>
    ///     The activity family's resume point, read as
    ///     <see cref="CalculateDeviceStatusCatchUpSinceAsync"/> reads device status.
    /// </summary>
    private async Task<DateTime?> CalculateActivityCatchUpSinceAsync(TConfig config)
    {
        var latest = await LatestActivityTimestampAsync();
        return TryCalculateCatchUpSince(latest, "activity") ?? HistoryStart(config);
    }

    /// <summary>
    ///     One treatment type's resume point: as <see cref="CalculateTreatmentSinceTimestampAsync(TConfig)"/>,
    ///     over the newest stored record of <paramref name="type"/> alone, for a source that fetches
    ///     each treatment type separately and so can leave one behind while its siblings advance.
    /// </summary>
    private async Task<DateTime?> CalculateTreatmentSinceTimestampAsync(TConfig config, SyncDataType type)
    {
        var latest = await FetchLatestWatermarkAsync(
            type.ToString(), () => LatestOrMovedTreatmentAsync(
                type, _publisher!.Treatments.GetLatestTreatmentTimestampAsync(type, ConnectorSource, WatermarkCeiling())));

        return CalculateSinceFromTimestamp(latest, type.ToString(), config);
    }

    /// <summary>
    ///     The state-span family's resume point: the most recent stored state span outside the
    ///     activity categories (minus the catch-up overlap), or <see cref="FirstSyncStart"/> when
    ///     none is stored.
    /// </summary>
    private async Task<DateTime?> CalculateStateSpanSinceTimestampAsync(TConfig config)
    {
        var latest = await FetchLatestWatermarkAsync(
            "state span", () => _publisher!.Metadata.GetLatestStateSpanTimestampAsync(ConnectorSource, WatermarkCeiling()));

        return CalculateSinceFromTimestamp(latest, "state spans", config);
    }

    private Task<DateTime?> LatestGlucoseTimestampAsync() =>
        LatestTimestampOnce(ResumeFamily.Glucose, "entry", () => _publisher!.Glucose.GetLatestEntryTimestampAsync(ConnectorSource, WatermarkCeiling()));

    private Task<DateTime?> LatestTreatmentTimestampAsync() =>
        LatestTimestampOnce(ResumeFamily.Treatments, "treatment", () => LatestOrMovedTreatmentAsync(
            null, _publisher!.Treatments.GetLatestTreatmentTimestampAsync(ConnectorSource, WatermarkCeiling())));

    /// <summary>
    ///     <paramref name="latest"/>, or the estimate when a person moved every record it could read. A null here
    ///     is a first sync, which reads the whole history again and publishes it as a backfill.
    /// </summary>
    private async Task<DateTime?> LatestOrMovedTreatmentAsync(SyncDataType? type, Task<DateTime?> latest)
    {
        if (await latest is { } stored)
            return stored;

        var moved = await _publisher!.Treatments.GetMovedTreatmentPointAsync(type, ConnectorSource);
        if (moved is not null)
            _estimatedPoints.Add(type is { } one ? ResumeKey.Of(one) : ResumeFamily.Treatments);
        return moved;
    }

    private Task<DateTime?> LatestDeviceStatusTimestampAsync() =>
        LatestTimestampOnce(ResumeFamily.DeviceStatus, "device status", () => _publisher!.Device.GetLatestDeviceStatusTimestampAsync(ConnectorSource, WatermarkCeiling()));

    private Task<DateTime?> LatestActivityTimestampAsync() =>
        LatestTimestampOnce(ResumeFamily.Activity, "activity", () => _publisher!.Metadata.GetLatestActivityTimestampAsync(ConnectorSource, WatermarkCeiling()));

    private Task<DateTime?> LatestTimestampOnce(ResumeFamily family, string name, Func<Task<DateTime?>> read)
    {
        if (!_latestTimestamps.TryGetValue(family, out var latest))
            _latestTimestamps[family] = latest = FetchLatestWatermarkAsync(name, read);
        return latest;
    }

    /// <summary>The bound every resume watermark is read under: <see cref="DeviceClockSkew.LatestCredible"/>.</summary>
    private DateTime WatermarkCeiling() => DeviceClockSkew.LatestCredible(Clock.GetUtcNow().UtcDateTime);

    /// <summary>
    ///     Reads one resume watermark of <paramref name="family"/>. A failed read propagates rather than
    ///     reading as null: a null watermark means "no prior data", which triggers an initial backfill,
    ///     unbounded for a connector whose <see cref="FirstSyncStart"/> is open, and for device status and
    ///     activity one whose <see cref="HistoryStart"/> is. A transient read failure must fail this cycle (retried next
    ///     interval), not be amplified into a full-history recrawl and republish.
    /// </summary>
    private async Task<DateTime?> FetchLatestWatermarkAsync(string family, Func<Task<DateTime?>> read)
    {
        if (_publisher is not { IsAvailable: true })
        {
            _logger.LogDebug(
                "API data submitter not available, cannot fetch latest {Family} timestamp", family);
            return null;
        }

        var timestamp = await read();
        if (timestamp.HasValue)
            _logger.LogInformation(
                "Latest {Family} timestamp from API for {ConnectorSource}: {Timestamp:yyyy-MM-dd HH:mm:ss} UTC",
                family, ConnectorSource, timestamp.Value);
        else
            _logger.LogDebug("No existing {Family} records found for {ConnectorSource}", family, ConnectorSource);
        return timestamp;
    }

    /// <summary>
    ///     The lower bound a family crawls from, given the caller's bound and the family's own
    ///     resume point: whichever of the two reaches further back, where an open resume point
    ///     reaches back without limit and an absent caller bound leaves the resume point standing.
    /// </summary>
    /// <remarks>
    ///     Neither bound may narrow the other. The resume point cannot narrow the caller's, because
    ///     an explicit <c>from</c> with no <c>to</c> is the shape an admin repairing a gap sends, and
    ///     answering that from the watermark returns nothing and reports it as a success. The
    ///     caller's cannot narrow the resume point either, since a family whose last crawl failed
    ///     still owes the range below it — an open resume point included, since that is a family
    ///     with nothing stored asking for the source's whole history.
    ///     <para>
    ///     A caller that supplies no bound is not asking for everything: the tenant's own sync
    ///     button sends none, and a family with a resume point still stands on it.
    ///     </para>
    /// </remarks>
    protected static DateTime? ResumeFrom(DateTime? requested, DateTime? resumePoint)
    {
        if (requested is null)
            return resumePoint;

        if (resumePoint is null)
            return null;

        return TimeBounds.Earlier(requested, resumePoint);
    }

    /// <summary>
    ///     The lower bound for a source that cannot crawl from an open one: as
    ///     <see cref="ResumeFrom(DateTime?, DateTime?)"/>, over a resume point already resolved to
    ///     a concrete timestamp.
    /// </summary>
    protected static DateTime ResumeFrom(DateTime? requested, DateTime resumePoint) =>
        ResumeFrom(requested, (DateTime?)resumePoint) ?? resumePoint;

    /// <summary>
    ///     Where a source that reads the family in one window starts: the start a window policy set
    ///     for the run (<see cref="RunScheduledAsync"/>), else the resume point of <paramref name="key"/>
    ///     on a scheduled run, else the caller's <see cref="SyncRequest.From"/> as given.
    /// </summary>
    /// <remarks>Declare what it reads with <see cref="WindowResumesFrom"/>.</remarks>
    protected static DateTime? WindowStart(SyncRequest request, ResumeKey key)
    {
        var resume = request.Resume;
        if (resume.HasRunStart)
            return resume.RunStart;
        return resume.Scheduled ? resume.Point(key) : request.From;
    }

    /// <summary>
    ///     <see cref="WindowStart"/> for a source that cannot read from an open start. Every run of such
    ///     a connector has one: a range names it or resolves to <see cref="HistoryStart"/>, and a
    ///     scheduled run's point falls back to <see cref="FirstSyncStart"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The connector's <see cref="HistoryStart"/> or <see cref="FirstSyncStart"/> is open, so the
    ///     run has no start.
    /// </exception>
    protected static DateTime ConcreteWindowStart(SyncRequest request, ResumeFamily family) =>
        Concrete(WindowStart(request, family));

    /// <summary><see cref="GaplessWindowStart"/>, as <see cref="ConcreteWindowStart"/> is of <see cref="WindowStart"/>.</summary>
    protected static DateTime ConcreteGaplessWindowStart(SyncRequest request, ResumeFamily family) =>
        Concrete(GaplessWindowStart(request, family));

    private static DateTime Concrete(DateTime? start) =>
        start ?? throw new InvalidOperationException("The run has no start, though this source cannot read from an open one.");

    /// <summary>
    ///     <see cref="WindowStart"/> for a family whose scheduled runs know nothing but its newest stored
    ///     record: a run that a caller started later than the family's resume point starts at that point
    ///     instead. What the run stores moves the point, and no scheduled run would then ask for the records
    ///     in between.
    /// </summary>
    /// <remarks>
    ///     A null start stays open. The connector declares the family in <see cref="ResumesFrom"/> for every
    ///     run. A crawl over a long history starts where it was asked to instead, and records those records as
    ///     owed (<see cref="SkippedBelow"/>).
    /// </remarks>
    protected static DateTime? GaplessWindowStart(SyncRequest request, ResumeKey key) =>
        !request.Resume.Scheduled && request.From is { } from
            ? ResumeFrom(from, request.Resume.Point(key))
            : WindowStart(request, key);

    /// <summary>
    ///     The lower bound a whole request, or one family of it, crawls from. A range is answered as
    ///     asked, from its <see cref="SyncRequest.From"/>: widening it back to a resume point below
    ///     re-crawls everything in between. An open-ended request goes through
    ///     <see cref="ResumeFrom(DateTime?, DateTime?)"/> with <paramref name="resumePoint"/>, which is
    ///     read only then, so the connector declares its points (<see cref="ResumesFrom"/>) only for one.
    /// </summary>
    protected static DateTime? ResumeFrom(SyncRequest request, Func<DateTime?> resumePoint) =>
        request.To is null ? ResumeFrom(request.From, resumePoint()) : request.From;

    /// <summary>
    ///     <see cref="ResumeFrom(SyncRequest, Func{DateTime?})"/>, over the <see cref="ResumePointAsync"/> of a
    ///     collection that resumes from stored records. It is read for a range too, for <see cref="SkippedBelow"/>.
    /// </summary>
    protected static async Task<DateTime?> ResumeFromAsync(SyncRequest request, Func<Task<DateTime?>> resumePoint)
    {
        var point = await resumePoint();
        return ResumeFrom(request, () => point);
    }

    /// <summary>How far below the newest stored record a catch-up starts, to absorb clock drift.</summary>
    protected static readonly TimeSpan CatchUpOverlap = TimeSpan.FromMinutes(5);

    /// <summary>
    ///     Applies the catch-up overlap to a latest-record timestamp: returns the timestamp
    ///     minus <see cref="CatchUpOverlap"/>, or <c>null</c> when there is no
    ///     usable prior timestamp.
    /// </summary>
    private DateTime? TryCalculateCatchUpSince(DateTime? latestTimestamp, string dataType)
    {
        if (latestTimestamp.HasValue && latestTimestamp.Value > DateTime.MinValue.AddMinutes(10))
        {
            var sinceWithOverlap = latestTimestamp.Value - CatchUpOverlap;

            _logger?.LogInformation(
                "Starting catch-up sync for {DataType} from {ConnectorSource} since {Since:yyyy-MM-dd HH:mm:ss} UTC",
                dataType,
                ConnectorSource,
                sinceWithOverlap
            );
            return sinceWithOverlap;
        }

        return null;
    }

    /// <summary>
    ///     When no prior data exists, falls back to <see cref="FirstSyncStart"/>, which may be
    ///     <c>null</c> (no lower bound) for connectors that import the source's full history.
    /// </summary>
    private DateTime? CalculateSinceFromTimestamp(DateTime? latestTimestamp, string dataType, TConfig config)
    {
        var catchUpSince = TryCalculateCatchUpSince(latestTimestamp, dataType);
        if (catchUpSince.HasValue)
            return catchUpSince.Value;

        var fallbackSince = FirstSyncStart(config);
        if (fallbackSince.HasValue)
            _logger?.LogInformation(
                "No existing {DataType} found for {ConnectorSource}, performing initial sync from {Since:yyyy-MM-dd HH:mm:ss} UTC",
                dataType,
                ConnectorSource,
                fallbackSince.Value
            );
        else
            _logger?.LogInformation(
                "No existing {DataType} found for {ConnectorSource}, performing initial sync over the source's full history",
                dataType,
                ConnectorSource
            );
        return fallbackSince;
    }

    /// <summary>
    ///     Lower bound applied to an initial sync when no prior data exists for a data type, read
    ///     through <see cref="FirstSyncStart"/>.
    ///     Connectors whose source is a full data export (e.g. Nightscout) override this to return
    ///     <c>null</c> so the first backfill imports the entire history; the default bounds the
    ///     initial window to <see cref="DefaultInitialSyncFloor"/> so a first sync against a
    ///     long-running source is not unbounded.
    /// </summary>
    protected virtual DateTime? InitialSyncFloor => DefaultInitialSyncFloor();

    /// <summary>The default initial backfill window: <see cref="ConnectorRunLimits.DefaultInitialSyncMonths"/> before now.</summary>
    protected DateTime DefaultInitialSyncFloor() =>
        ConnectorRunLimits.InitialSyncFloor(Clock.GetUtcNow().UtcDateTime);

    /// <summary>
    ///     Where a scheduled sync of a family with nothing stored starts: the later of
    ///     <see cref="InitialSyncFloor"/> and <see cref="HistoryStart"/>, where <c>null</c> is
    ///     unbounded, so one bound alone stands and two leave the start open.
    /// </summary>
    protected DateTime? FirstSyncStart(TConfig config) => TimeBounds.Later(InitialSyncFloor, HistoryStart(config));

    /// <summary>
    ///     <see cref="FirstSyncStart"/> for a source that cannot read from an open start, which
    ///     begins at <see cref="DefaultInitialSyncFloor"/> when both bounds are open.
    /// </summary>
    protected DateTime ConcreteFirstSyncStart(TConfig config) => FirstSyncStart(config) ?? DefaultInitialSyncFloor();

    /// <summary>
    ///     Where a range naming no lower bound starts: the
    ///     <see cref="BaseConnectorConfiguration.HistoryReach"/> of <paramref name="config"/>. <c>null</c> for a source that serves its whole
    ///     history and reads from an open start; a connector whose whole history needs a concrete
    ///     start overrides it.
    /// </summary>
    /// <remarks><see cref="FirstSyncStart"/> also bounds a scheduled first sync by it.</remarks>
    protected virtual DateTime? HistoryStart(TConfig config) =>
        config.HistoryReach().StartFrom(Clock.GetUtcNow().UtcDateTime);

    /// <summary>
    ///     The oldest instant the declared <see cref="ConnectorRegistrationAttribute.HistoryReach"/> covers
    ///     from <paramref name="now"/>, for a static member that has no <see cref="Clock"/>.
    ///     <c>null</c> for a source that serves its whole history.
    /// </summary>
    protected static DateTime? HistoryStartAt(DateTime now) => Registration?.HistoryReach.StartFrom(now);

    /// <summary>
    ///     Core synchronization logic: fetches and publishes the data types
    ///     <see cref="ResolveActiveTypes"/> resolves for the run. Shared between the manual and
    ///     background sync flows. There is deliberately no default implementation: a connector that
    ///     advertises data types it does not sync would fail silently, so the omission is a compile
    ///     error instead.
    /// </summary>
    protected abstract Task<SyncResult> PerformSyncInternalAsync(
        SyncRequest request,
        TConfig config,
        CancellationToken cancellationToken);

    /// <summary>
    ///     The data types one run of <see cref="PerformSyncInternalAsync"/> may touch: what the
    ///     caller asked for, narrowed to what the tenant has switched on. An empty
    ///     <see cref="SyncRequest.DataTypes"/> asks for everything, which is how an unfiltered cursor
    ///     reset arrives; a narrowed one is an operator re-pulling a single type and must not drag
    ///     the rest of the connector's history back with it.
    /// </summary>
    /// <remarks>
    ///     Answered rather than written back into <paramref name="request"/>: a tenant-wide cursor
    ///     reset builds one <see cref="SyncRequest"/> and hands the same instance to every connector
    ///     it fans out to, so a connector recording its own answer there would narrow the next
    ///     connector's run to its own supported types.
    /// </remarks>
    protected HashSet<SyncDataType> ResolveActiveTypes(SyncRequest request, TConfig config)
    {
        var enabled = EnabledTypes(config);
        return request.DataTypes.Count == 0 ? enabled : [.. request.DataTypes.Where(enabled.Contains)];
    }

    /// <summary>The data types the tenant has switched on, whatever the caller asked for.</summary>
    protected HashSet<SyncDataType> EnabledTypes(TConfig config) => [.. config.GetEnabledDataTypes(SupportedDataTypes)];

    /// <summary>
    ///     The broadcast origin for this run's glucose-family publishes: <see cref="WriteOrigin.Backfill"/>
    ///     on the source's first-ever glucose sync (no prior data — suppress so a first sync of history
    ///     doesn't flood clients), else <see cref="WriteOrigin.Live"/>. Memoized for the run.
    /// </summary>
    protected Task<WriteOrigin> GlucosePublishOriginAsync() =>
        ResolvePublishOriginAsync(LatestGlucoseTimestampAsync);

    /// <summary>
    ///     The broadcast origin for this run's care-family (treatment) publishes — Bolus, CarbIntake,
    ///     BG check, calculations, basal, notes, device events. Backfill on the source's first-ever
    ///     treatment sync, else Live. Memoized for the run.
    /// </summary>
    protected Task<WriteOrigin> TreatmentPublishOriginAsync() =>
        ResolvePublishOriginAsync(LatestTreatmentTimestampAsync);

    /// <summary>
    ///     The broadcast origin for this run's device-status (snapshot) publishes — APS, pump, and uploader
    ///     snapshots. Backfill on the source's first-ever device-status sync (suppress so a first sync of
    ///     history doesn't flood the device category), else Live. Memoized for the run.
    /// </summary>
    protected Task<WriteOrigin> DevicePublishOriginAsync() =>
        ResolvePublishOriginAsync(LatestDeviceStatusTimestampAsync);

    /// <summary>
    ///     The broadcast origin for this run's activity-family publishes: activity spans, heart rate, steps
    ///     and body weight. Backfill on the source's first-ever activity sync, else Live. Memoized for the run.
    /// </summary>
    protected Task<WriteOrigin> ActivityPublishOriginAsync() =>
        ResolvePublishOriginAsync(LatestActivityTimestampAsync);

    /// <summary>
    ///     Resolves a publish origin from a resume watermark: Backfill when no prior data exists (initial
    ///     full-history sync), else Live. When the publisher is unavailable the publish will fail anyway,
    ///     so the origin is irrelevant and defaults to Live.
    /// </summary>
    private async Task<WriteOrigin> ResolvePublishOriginAsync(Func<Task<DateTime?>> latestTimestamp)
    {
        if (_publisher is not { IsAvailable: true })
            return WriteOrigin.Live;
        return await latestTimestamp() is null ? WriteOrigin.Backfill : WriteOrigin.Live;
    }

    /// <summary>
    ///     Whether the connector stores <paramref name="record"/>. One it leaves out is stored already in a way the
    ///     record's own id does not show.
    /// </summary>
    protected virtual bool Stores(TConfig config, object record) => true;

    /// <summary>
    ///     Publishes one record type's batch through its <see cref="PublishRoutes"/> entry when the
    ///     type is active, reporting progress and recording the outcome through
    ///     <see cref="RecordPublishOutcome(SyncResult, SyncDataType, int, bool, string?)"/>.
    /// </summary>
    /// <param name="result">The run's result, which the count and any failure are recorded on.</param>
    /// <param name="activeTypes">The types the tenant enabled; an inactive type publishes nothing.</param>
    /// <param name="records">The batch to publish.</param>
    /// <param name="config">The configuration the route's preparation step reads.</param>
    /// <param name="cancellationToken">Cancels the publish.</param>
    /// <param name="dataType">The type to gate and count under when more than one governs the record type.</param>
    /// <param name="context">
    ///     Detail about this batch — where it came from, or what it held — appended to the success log
    ///     in parentheses.
    /// </param>
    /// <param name="origin">
    ///     The origin to write with in place of the route's family origin, for a batch the connector
    ///     knows is current however little the source has stored: a first sync's
    ///     <see cref="WriteOrigin.Backfill"/> would keep it from what reacts to live writes.
    /// </param>
    /// <param name="publish">
    ///     The publisher member to write with in place of the route's, for a batch that passes one of its
    ///     optional arguments. The batch is stamped, gated and counted as the route's would be.
    /// </param>
    /// <returns>
    ///     Whether the batch reached the tenant, or the connector stores none of it (<see cref="Stores"/>). An
    ///     inactive type, an empty batch and a rejected publish are alike <c>false</c>: no record was accepted in any of them.
    /// </returns>
    protected async Task<bool> PublishRecordTypeAsync<T>(
        SyncResult result,
        HashSet<SyncDataType> activeTypes,
        List<T> records,
        TConfig config,
        CancellationToken cancellationToken,
        string? context = null,
        SyncDataType? dataType = null,
        WriteOrigin? origin = null,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>>? publish = null)
        where T : class
    {
        var route = PublishRoutes.For<T>();
        var type = dataType ?? route.DefaultDataType;
        if (!route.DataTypes.Contains(type))
            throw new ArgumentException(
                $"{typeof(T).Name} is not published under {type}.", nameof(dataType));

        if (!activeTypes.Contains(type)) return false;

        var stored = records.FindAll(record => Stores(config, record));
        if (stored.Count == 0)
        {
            RecordPublishOutcome(result, type, 0, success: true);
            return records.Count > 0;
        }

        records = stored;

        await ReportSyncMessageAsync(SyncMessageType.PublishingDataType,
            new() { ["count"] = records.Count.ToString(), ["dataType"] = type.ToString() },
            cancellationToken);

        var success = await PublishApartAsync(records, config, origin, (part, given) => DispatchAsync(route, part, config, false,
            (publisher, resolved) => (publish ?? PublishOf(route))(publisher, part, ConnectorSource, resolved, cancellationToken),
            given,
            publish is null ? RedateFor(route, part, cancellationToken) : null));
        RecordPublishOutcome(result, type, records.Count, success, context);
        return success;
    }

    /// <summary>
    ///     The origin <paramref name="record"/> is published with, or null for that of the run: a source whose history is
    ///     stored for the first time and one that is read on.
    /// </summary>
    protected virtual WriteOrigin? OriginOf(TConfig config, object record) => null;

    /// <summary>
    ///     Publishes <paramref name="records"/> through <paramref name="publish"/>, each with its own origin
    ///     (<see cref="OriginOf"/>), those that are no news last. With an <paramref name="origin"/>, all under it.
    /// </summary>
    protected async Task<bool> PublishApartAsync<T>(
        List<T> records, TConfig config, WriteOrigin? origin, Func<List<T>, WriteOrigin?, Task<bool>> publish) where T : class
    {
        var landed = true;
        foreach (var part in records.GroupBy(record => origin ?? OriginOf(config, record)).OrderBy(part => part.Key is WriteOrigin.Backfill))
            landed &= await publish([.. part], part.Key);
        return landed;
    }

    /// <summary>
    ///     Gives the stored temp basals the rate and the length <paramref name="spans"/> have for them
    ///     (<see cref="ITreatmentPublisher.CorrectTempBasalsAsync"/>), before a publish, which skips them.
    /// </summary>
    /// <returns>Whether the store took them.</returns>
    protected async Task<bool> CorrectTempBasalsAsync(
        IConnectorPublisher publisher, IEnumerable<TempBasal> spans, WriteOrigin origin, CancellationToken cancellationToken)
    {
        try
        {
            await publisher.Treatments.CorrectTempBasalsAsync(spans, ConnectorSource, origin, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, cancellationToken))
        {
            _logger.LogError(
                ex, "[{ConnectorSource}] Could not give stored temp basals what the source now sends", ConnectorSource);
            return false;
        }
    }

    /// <summary>
    ///     Deletes the stored boluses of <paramref name="legacyIds"/>, which the source now says gave no insulin. One that
    ///     a person edited stays.
    /// </summary>
    protected async Task DeleteBolusesOfNothingAsync(IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken)
    {
        if (legacyIds.Count == 0 || _publisher is not { IsAvailable: true } publisher)
            return;

        var stored = await publisher.Treatments.GetStoredBolusesAsync(ConnectorSource, legacyIds, cancellationToken);
        var gone = stored.Where(row => row.Value.EditedFields is not { Length: > 0 }).Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        if (gone.Count > 0)
            await publisher.Treatments.DeleteBolusesAsync(ConnectorSource, gone, cancellationToken);
    }

    /// <summary>
    ///     Deletes the stored boluses that <paramref name="answer"/> shows to be removed at the source
    ///     (<see cref="SourceAnswer.Removed"/>). Call it once the answer is published, so that a dose the source gives another
    ///     id is never missing. A null answer or time proves nothing.
    /// </summary>
    protected async Task DeleteRemovedBolusesAsync(
        SourceAnswer? answer, DateTime? accountSince, CancellationToken cancellationToken)
    {
        if (answer is null || accountSince is not { } since || _publisher is not { IsAvailable: true } publisher)
            return;

        var stored = await publisher.Treatments.GetStoredBolusesAsync(
            ConnectorSource, answer.After, answer.Before, cancellationToken);
        if (answer.Removed(stored, since) is { Count: > 0 } removed)
            LogRemoved(await publisher.Treatments.DeleteUnchangedBolusesAsync(removed, ConnectorSource, cancellationToken), "boluses");
    }

    /// <summary>As <see cref="DeleteRemovedBolusesAsync"/>, for carb intakes.</summary>
    /// <returns>How many were deleted.</returns>
    protected async Task<int> DeleteRemovedCarbIntakesAsync(
        SourceAnswer? answer, DateTime? accountSince, CancellationToken cancellationToken)
    {
        if (answer is null || accountSince is not { } since || _publisher is not { IsAvailable: true } publisher)
            return 0;

        var stored = await publisher.Treatments.GetStoredCarbIntakesAsync(
            ConnectorSource, answer.After, answer.Before, cancellationToken);
        if (answer.Removed(stored, since) is not { Count: > 0 } removed)
            return 0;

        var deleted = await publisher.Treatments.DeleteUnchangedCarbIntakesAsync(removed, ConnectorSource, cancellationToken);
        LogRemoved(deleted, "carb intakes");
        return deleted;
    }

    private void LogRemoved(int count, string what)
    {
        if (count > 0)
            _logger.LogInformation("[{ConnectorSource}] Deleted {Count} {What} that the source no longer has", ConnectorSource, count, what);
    }

    /// <summary>
    ///     Publishes a batch through its record type's route without the per-type bookkeeping of
    ///     <see cref="PublishRecordTypeAsync{T}"/>: no count, no progress message. Every route dispatch
    ///     goes through <see cref="DispatchAsync{T, TOut}"/>.
    /// </summary>
    protected async Task<bool> PublishByRouteAsync<T>(
        IEnumerable<T> records,
        TConfig config,
        CancellationToken cancellationToken,
        WriteOrigin? origin = null,
        Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>>? publish = null) where T : class
    {
        var route = PublishRoutes.For<T>();
        return await DispatchAsync(route, records, config, false,
            (publisher, resolved) => (publish ?? PublishOf(route))(publisher, records, ConnectorSource, resolved, cancellationToken),
            origin,
            publish is null ? RedateFor(route, records, cancellationToken) : null);
    }

    /// <summary>
    ///     Publishes a batch of glucose readings that can reach far back. The ones older than
    ///     <see cref="LiveSpan"/> are written as a backfill, so months of them are neither broadcast nor
    ///     written back to Nightscout one by one.
    /// </summary>
    /// <remarks>
    ///     The recent part goes first, so alerts do not wait for the older one. It keeps the origin the run
    ///     would give it, read before anything is written: on a first sync that is a backfill too.
    /// </remarks>
    /// <returns>Whether every reading reached the tenant.</returns>
    protected async Task<bool> PublishOlderGlucoseSilentlyAsync(
        SyncResult result,
        HashSet<SyncDataType> activeTypes,
        List<SensorGlucose> readings,
        TConfig config,
        CancellationToken cancellationToken)
    {
        var origin = await GlucosePublishOriginAsync();
        var liveFrom = Clock.GetUtcNow().UtcDateTime - LiveSpan;
        var recent = readings.Where(r => r.Timestamp >= liveFrom).ToList();
        var older = readings.Where(r => r.Timestamp < liveFrom).ToList();

        var recentLanded = await PublishRecordTypeAsync(
            result, activeTypes, recent, config, cancellationToken, origin: origin);
        var olderLanded = await PublishRecordTypeAsync(
            result, activeTypes, older, config, cancellationToken, origin: WriteOrigin.Backfill);
        return (recentLanded || recent.Count == 0) && (olderLanded || older.Count == 0);
    }

    /// <summary>
    ///     Publishes, through <see cref="PublishOlderGlucoseSilentlyAsync"/>, the sensor readings a source received
    ///     behind a newer one, which the resume point has passed. They are stored only where none is held
    ///     (<see cref="LateReadings"/>), so a reading the source dates a little differently puts no second one beside it.
    /// </summary>
    /// <param name="result">The run's result, which the count and any failure are recorded on.</param>
    /// <param name="activeTypes">The types the tenant enabled.</param>
    /// <param name="devices">The readings of each device, oldest first.</param>
    /// <param name="sameReadingWindow">How near a held reading, or one of another device, a reading is left out.</param>
    /// <param name="config">The configuration the publish reads.</param>
    /// <param name="cancellationToken">Cancels the read of the held times and the publish.</param>
    /// <returns>Whether every missing reading reached the tenant.</returns>
    protected async Task<bool> PublishLateGlucoseAsync(
        SyncResult result,
        HashSet<SyncDataType> activeTypes,
        IEnumerable<IReadOnlyList<SensorGlucose>> devices,
        TimeSpan sameReadingWindow,
        TConfig config,
        CancellationToken cancellationToken)
    {
        var read = devices.Where(readings => readings.Count > 0).ToList();
        if (read.Count == 0 || !activeTypes.Contains(SyncDataType.Glucose))
            return true;

        var held = _publisher is { IsAvailable: true } publisher
            ? await publisher.Glucose.GetHeldSensorGlucoseTimesAsync(
                ConnectorSource,
                read.Min(readings => readings[0].Timestamp) - sameReadingWindow,
                read.Max(readings => readings[^1].Timestamp) + sameReadingWindow,
                cancellationToken)
            : [];
        return await PublishOlderGlucoseSilentlyAsync(
            result, activeTypes, LateReadings.WhereMissing(read, held, sameReadingWindow), config, cancellationToken);
    }

    /// <summary>How far back a record that a run reads again or late is still published live, so alerts and followers see it.</summary>
    protected static readonly TimeSpan LiveSpan = TimeSpan.FromHours(24);

    /// <summary>
    ///     Publishes through a route that hands back its publisher's result, for a caller that needs
    ///     more than whether it landed.
    /// </summary>
    /// <returns>The result, or null when the publisher is unavailable or reported a failure.</returns>
    protected async Task<TResult?> PublishByRouteForResultAsync<T, TResult>(
        IEnumerable<T> records,
        TConfig config,
        CancellationToken cancellationToken) where T : class where TResult : class
    {
        var route = PublishRoutes.ForResult<T, TResult>();
        return await DispatchAsync<T, TResult?>(route, records, config, null,
            (publisher, origin) => route.PublishForResult(publisher, records, ConnectorSource, origin, cancellationToken));
    }

    /// <summary>
    ///     Writes through the record type's "recent" member only what the store does not already hold.
    /// </summary>
    /// <returns>How many records were written, or null when the publisher is unavailable or reported a failure.</returns>
    /// <exception cref="InvalidOperationException">The record type's route has no recent member.</exception>
    protected async Task<int?> PublishRecentByRouteAsync<T>(
        IEnumerable<T> records,
        TConfig config,
        CancellationToken cancellationToken,
        WriteOrigin? origin = null) where T : class
    {
        var route = PublishRoutes.For<T>();
        var publishRecent = route.PublishRecent
            ?? throw new InvalidOperationException($"{typeof(T).Name} has no recent publish member.");
        return await DispatchAsync<T, int?>(route, records, config, null,
            (publisher, resolved) => publishRecent(publisher, records, ConnectorSource, resolved, cancellationToken),
            origin);
    }

    /// <summary>
    ///     Writes records whose values the source changed onto their stored rows through
    ///     <paramref name="replace"/>, with the identity and the origin a publish of them would have.
    /// </summary>
    /// <returns>How many rows changed: none when the publisher is unavailable. A failure of the store is thrown.</returns>
    protected async Task<int> ReplaceChangedAsync<T>(
        IReadOnlyList<ChangedRecord<T>> changes,
        TConfig config,
        Func<IConnectorPublisher, WriteOrigin, Task<int>> replace) where T : class =>
        changes.Count == 0
            ? 0
            : await DispatchAsync(
                PublishRoutes.For<T>(), changes.Select(change => change.Record).ToList(), config, 0, replace);

    /// <summary>
    ///     The one place the publisher is checked for availability, each record is stamped with its
    ///     <see cref="ConnectorRecordIdentity"/>, the route's preparation step is run and its origin
    ///     family is resolved. Every record of one dispatch is stamped with one instant.
    /// </summary>
    /// <param name="route">The record type's route: its preparation step and origin family.</param>
    /// <param name="records">The batch, stamped before it is written.</param>
    /// <param name="config">The configuration the route's preparation step reads.</param>
    /// <param name="unavailable">What a caller gets when the publisher is unavailable.</param>
    /// <param name="publish">Writes the batch under the origin resolved for it.</param>
    /// <param name="originOverride">The origin to write with in place of the route's family.</param>
    /// <param name="redate">Moves the stored rows first, when the run does so (<see cref="RedateFor{T}"/>); a failure is a failed publish.</param>
    private async Task<TOut> DispatchAsync<T, TOut>(
        PublishRoute<T> route,
        IEnumerable<T> records,
        TConfig config,
        TOut unavailable,
        Func<IConnectorPublisher, WriteOrigin, Task<TOut>> publish,
        WriteOrigin? originOverride = null,
        Func<IConnectorPublisher, Task<bool>>? redate = null) where T : class
    {
        if (_publisher is not { IsAvailable: true } publisher)
        {
            _logger?.LogWarning("Publisher not available for {RecordType} submission", typeof(T).Name);
            return unavailable;
        }

        var stampedAt = Clock.GetUtcNow().UtcDateTime;
        foreach (var record in records)
        {
            ConnectorRecordIdentity.Stamp(record, ConnectorSource, stampedAt);
            route.Prepare?.Invoke(record, config);
        }

        var origin = originOverride ?? route.Origin switch
        {
            PublishOriginFamily.Glucose => await GlucosePublishOriginAsync(),
            PublishOriginFamily.Treatment => await TreatmentPublishOriginAsync(),
            PublishOriginFamily.Device => await DevicePublishOriginAsync(),
            PublishOriginFamily.Activity => await ActivityPublishOriginAsync(),
            _ => WriteOrigin.Live,
        };

        if (redate is not null && !await redate(publisher))
            return unavailable;

        return await publish(publisher, origin);
    }

    /// <summary>
    ///     The publish a run uses for <paramref name="route"/>: the route's re-correction publish, which
    ///     deletes nothing, while the run re-corrects and one is named.
    /// </summary>
    private Func<IConnectorPublisher, IEnumerable<T>, string, WriteOrigin, CancellationToken, Task<bool>> PublishOf<T>(
        PublishRoute<T> route) where T : class =>
        _recorrecting && route.PublishRecorrection is { } publish ? publish : route.Publish;

    /// <summary>
    ///     What a re-correction, or a run that <see cref="MovesStoredRecords"/>, does with the stored rows of
    ///     <paramref name="records"/> before they are published, for a record type whose route names one, and
    ///     nothing for any other run.
    /// </summary>
    private Func<IConnectorPublisher, Task<bool>>? RedateFor<T>(
        PublishRoute<T> route, IEnumerable<T> records, CancellationToken cancellationToken) where T : class =>
        (_recorrecting || MovesStoredRecords) && !_redatedRecordTypes.Contains(route.RecordType) && route.Redate is { } redate
            ? publisher => redate(publisher, records, ConnectorSource, cancellationToken)
            : null;

    /// <summary>
    ///     The bookkeeping every published record type owes the run: the per-type count the tenant's
    ///     sync card renders, the canonical failure string, and the success log. Connectors whose
    ///     publish shape does not fit <see cref="PublishRecordTypeAsync{T}"/> — a streaming crawl that
    ///     publishes page by page, or one fetch feeding several types — record through this instead of
    ///     writing the three by hand.
    /// </summary>
    /// <remarks>
    ///     A type the sync looked at records a count even when it came back empty: the card renders a
    ///     badge per key, so a missing key reads as "never checked" rather than "checked, found
    ///     nothing". Counts accumulate, so a paginated crawl can report each page and a later empty
    ///     page cannot erase what an earlier one landed. A person reads the count as stored, so a batch
    ///     whose publish failed adds nothing, although part of it may be stored: the publisher does not
    ///     say how much. What it withheld as deleted is <see cref="SyncResult.ItemsSkipped"/>.
    /// </remarks>
    /// <param name="result">The run's result, which the count and any failure are recorded on.</param>
    /// <param name="dataType">The type the count is recorded under.</param>
    /// <param name="count">The records handed to the publisher.</param>
    /// <param name="success">Whether the publisher reported success; a failure fails the run.</param>
    /// <param name="context">
    ///     Detail about this batch — where it came from, or what it held — appended to the success log
    ///     in parentheses.
    /// </param>
    protected void RecordPublishOutcome(
        SyncResult result,
        SyncDataType dataType,
        int count,
        bool success,
        string? context = null)
    {
        result.ItemsSynced.TryGetValue(dataType, out var previous);
        result.ItemsSynced[dataType] = previous + (success ? count : 0);

        if (!success)
        {
            RecordFailure(result, $"{dataType} publish failed", ConnectorSyncReason.PublishFailed, PublishFailedDetail);
        }
        else if (count > 0)
        {
            _logger.LogInformation("[{ConnectorSource}] Synced {Count} {Type} records{Context}",
                ConnectorSource, count, dataType, context != null ? $" ({context})" : "");
        }
    }

    /// <summary>
    ///     <see cref="RecordPublishOutcome(SyncResult, SyncDataType, int, bool, string?)"/> of a whole crawl:
    ///     the pages it published before a refused one count.
    /// </summary>
    protected void RecordPublishOutcome(SyncResult result, SyncDataType dataType, PagedCrawlOutcome outcome)
    {
        RecordPublishOutcome(result, dataType, outcome.Count, success: true);
        if (!outcome.Success)
            RecordPublishOutcome(result, dataType, 0, success: false);
    }

    /// <summary>
    ///     The counterpart of <see cref="RecordPublishOutcome(SyncResult, SyncDataType, int, bool, string?)"/> one level up: a fetch that came back
    ///     with nothing because it failed, reported as a failure of the run but only for a type the
    ///     tenant enabled. Records no count — the source was never reached, and a count is a claim it
    ///     was (see the remarks on <see cref="RecordPublishOutcome(SyncResult, SyncDataType, int, bool, string?)"/>).
    /// </summary>
    /// <remarks>
    ///     A failed run withholds the connector's last-successful-sync stamp and shows the tenant a
    ///     red connector, so a fetch issued only to support another type — a bolus fetch feeding a
    ///     carb correlation — must not be able to fail the sync. Losing it costs that correlation and
    ///     nothing else. The failure is sticky rather than fatal: whatever the run already fetched
    ///     still publishes.
    /// </remarks>
    /// <param name="result">The run's result, which the failure is recorded on.</param>
    /// <param name="dataType">The type whose fetch failed.</param>
    /// <param name="activeTypes">The types the tenant enabled; the failure of any other is only logged.</param>
    /// <param name="error">
    ///     What the source said, in place of "Failed to fetch {type}". The same error from several
    ///     types is recorded once.
    /// </param>
    /// <param name="failure">Why the fetch failed; <see cref="RequestFailure"/> when null.</param>
    protected void RecordFetchFailure(
        SyncResult result,
        SyncDataType dataType,
        HashSet<SyncDataType> activeTypes,
        string? error = null,
        FetchFailure? failure = null)
    {
        if (!activeTypes.Contains(dataType))
        {
            _logger.LogDebug(
                "[{ConnectorSource}] {DataType} fetch failed for a type that is switched off",
                ConnectorSource, dataType);
            return;
        }

        RecordFailure(result, error ?? $"Failed to fetch {dataType}", failure ?? RequestFailure, FetchFailedDetail, ReadOf(dataType));
    }

    /// <summary>
    ///     Records a fetch the whole run rests on as failed. <paramref name="failure"/> is why;
    ///     <see cref="RequestFailure"/> for a fetch that answered with nothing.
    /// </summary>
    protected static void RecordFetchFailure(SyncResult result, string error, FetchFailure failure) =>
        RecordFailure(result, error, failure, error);

    private static ConnectorRead ReadOf(SyncDataType dataType) => Enum.Parse<ConnectorRead>(dataType.ToString());

    /// <summary>
    ///     The failure a connector raises when the source did not answer, for the fetches whose
    ///     caller cannot tell a failure from a result by its shape.
    /// </summary>
    /// <remarks>
    ///     A fetch that failed is not an answer, and must never be read as one. Standing in an empty
    ///     result ends a paginated crawl at the page that broke and reports the truncation as a
    ///     successful sync, and it advances whatever the connector resumes from next cycle — a
    ///     persisted backfill low-water mark, or the newest record now stored locally — past history
    ///     that was never read, so the gap outlives the failure instead of being repaired. A source
    ///     with nothing left to give answers with an empty payload; that is what ends a crawl.
    /// </remarks>
    /// <param name="operationName">What was fetched, as the message names it.</param>
    /// <param name="detail">
    ///     What the source did, when the caller knows it and the reader would otherwise have to read
    ///     the connector logs to find out — which a hosted tenant cannot do.
    /// </param>
    /// <param name="failure">
    ///     Why the fetch failed; <see cref="RequestFailure"/> when null. A caller whose request was
    ///     answered passes one, since the last failed request is then another one.
    /// </param>
    protected Exception FetchFailed(string operationName, string? detail = null, FetchFailure? failure = null) =>
        new SourceFetchException(
            detail is null
                ? $"{operationName} fetch failed; see preceding connector logs"
                : $"{operationName} fetch failed: {detail}",
            failure ?? RequestFailure);

    /// <summary>
    ///     Records <paramref name="ex"/> as a failure of the run under <paramref name="error"/>, with the
    ///     cause it names (<see cref="ConnectorFaults.ReasonOf(Exception)"/>).
    /// </summary>
    /// <param name="result">The run's result, which the failure is recorded on.</param>
    /// <param name="ex">The failure.</param>
    /// <param name="error">The detail for the log.</param>
    /// <param name="read">What the run read when it failed, when the caller knows.</param>
    protected static void RecordError(SyncResult result, Exception ex, string error, ConnectorRead? read = null)
    {
        result.Success = false;
        NameRun(result, new(ConnectorFaults.ReasonOf(ex) ?? ConnectorSyncReason.Failed, ConnectorFaults.StatusOf(ex)), read);
        result.Errors.Add(error);
    }

    /// <summary>
    ///     Records an exception that stopped one record type, so the run's other types still sync
    ///     and the run reports failure.
    /// </summary>
    protected void RecordTypeSyncError(SyncResult result, SyncDataType dataType, Exception ex) =>
        RecordTypeSyncError(result, ReadOf(dataType), ex);

    /// <inheritdoc cref="RecordTypeSyncError(SyncResult, SyncDataType, Exception)"/>
    protected void RecordTypeSyncError(SyncResult result, ConnectorRead dataType, Exception ex) =>
        RecordStepSyncError(result, dataType.ToString(), ex, dataType);

    /// <summary>
    ///     <see cref="RecordTypeSyncError(SyncResult, SyncDataType, Exception)"/> for a step that is not the read of
    ///     one type, so the run names no read for it.
    /// </summary>
    protected void RecordStepSyncError(SyncResult result, string step, Exception ex) =>
        RecordStepSyncError(result, step, ex, read: null);

    private void RecordStepSyncError(SyncResult result, string step, Exception ex, ConnectorRead? read)
    {
        result.Success = false;
        if (TrackIfRefused(ex, $"The {step} sync"))
            return;

        RecordError(result, ex, $"Failed to sync {step}: {ex.Message}", read);
        _logger.LogError(ex, "Failed to sync {DataType} for {Connector}", step, ConnectorSource);
    }

    /// <summary>
    ///     Records an exception that stopped the run part-way. Caught rather than left to the
    ///     caller, which would also log and report it, because a thrown run loses the counts of the
    ///     types it had already published and the tenant's sync card would show them as unchecked.
    /// </summary>
    protected void RecordSyncError(SyncResult result, Exception ex)
    {
        result.Success = false;
        if (TrackIfRefused(ex, "The sync"))
            return;

        _logger.LogError(ex, "[{ConnectorSource}] Sync failed", ConnectorSource);
        RecordError(result, ex, $"Sync error: {ex.Message}");
    }

    /// <summary>
    ///     The log detail a run carries when it failed and the reader has no <see cref="SyncResult.Errors"/>
    ///     to go on. The first recorded failure names the run, so a fetch that fell over followed by a
    ///     publish rejection still reads as the fetch failure that started it.
    /// </summary>
    protected const string FetchFailedDetail = "Sync failed while fetching data";

    /// <inheritdoc cref="FetchFailedDetail"/>
    protected const string PublishFailedDetail = "Sync failed while publishing data";

    /// <summary>
    ///     The first recorded failure names the run, so a fetch that fell over followed by a publish
    ///     rejection still reads as the fetch failure that started it.
    /// </summary>
    private static void RecordFailure(
        SyncResult result, string error, FetchFailure failure, string detail, ConnectorRead? read = null)
    {
        if (result.Errors.Count == 0)
            result.Message = detail;

        NameRun(result, failure, read);
        result.Success = false;

        // A windowed sync meets the same failure once per chunk, and the terminal progress message
        // joins every entry, so the tenant reads one line per distinct failure rather than per chunk.
        if (!result.Errors.Contains(error))
            result.Errors.Add(error);
    }

    /// <summary>
    ///     Gives the run the reason of <paramref name="failure"/>, and the read that failed, when no earlier
    ///     failure named it. An earlier <see cref="ConnectorSyncReason.Failed"/> gives way to any reason, and an earlier
    ///     <see cref="ConnectorSyncReason.FetchFailed"/> to any that names a cause, which a rejected
    ///     publish does not name for a fetch.
    /// </summary>
    /// <remarks>
    ///     <see cref="ConnectorSyncReason.Failed"/> also covers a defect and a failed store, which are no failed
    ///     read, so it names one only when the source answered with a status.
    /// </remarks>
    private static void NameRun(SyncResult result, FetchFailure failure, ConnectorRead? read = null)
    {
        var named = result.Reason switch
        {
            null => false,
            ConnectorSyncReason.Failed => failure.Reason is ConnectorSyncReason.Failed,
            ConnectorSyncReason.FetchFailed => failure.Reason
                is ConnectorSyncReason.Failed or ConnectorSyncReason.FetchFailed or ConnectorSyncReason.PublishFailed,
            _ => true,
        };
        if (named)
            return;

        result.Reason = failure.Reason;
        result.FailedRead = read is { } failed && (failure.Status is not null || failure.Reason is not ConnectorSyncReason.Failed)
            ? new ConnectorFailedRead(failed, failure.Status)
            : null;
    }

    private static bool IsFetchOrPublishFailure(ConnectorSyncReason? reason) =>
        reason is null
            or ConnectorSyncReason.Failed
            or ConnectorSyncReason.FetchFailed
            or ConnectorSyncReason.AccessRefused
            or ConnectorSyncReason.RateLimited
            or ConnectorSyncReason.SourceUnreachable
            or ConnectorSyncReason.SourceUnavailable
            or ConnectorSyncReason.AnswerUnreadable
            or ConnectorSyncReason.PublishFailed;

    /// <summary>
    ///     Records a failure whose <paramref name="reason"/> tells the person what is wrong. It names the run over a
    ///     failed fetch or publish, whichever came first.
    /// </summary>
    protected void RecordNamedFailure(SyncResult result, ConnectorSyncReason reason, string error)
    {
        _logger.LogWarning("[{ConnectorSource}] {Error}", ConnectorSource, error);
        RecordFailure(result, error, reason, error);
        if (IsFetchOrPublishFailure(result.Reason))
            result.Reason = reason;
    }

    /// <summary>
    ///     Reports a sync-progress message to the reporter supplied for this run, if any. The
    ///     message type carries the phase, so a terminal message cannot be emitted as in-progress.
    /// </summary>
    protected Task ReportSyncMessageAsync(
        SyncMessageType messageType,
        Dictionary<string, string>? messageParams,
        CancellationToken cancellationToken,
        string? errorMessage = null)
    {
        if (_progressReporter is null) return Task.CompletedTask;

        return _progressReporter.ReportProgressAsync(new SyncProgressEvent
        {
            ConnectorId = ConnectorId,
            ConnectorName = ServiceName,
            Phase = PhaseOf(messageType),
            ErrorMessage = errorMessage,
            MessageType = messageType,
            MessageParams = messageParams,
            Timestamp = Clock.GetUtcNow(),
        }, cancellationToken);
    }

    private static SyncPhase PhaseOf(SyncMessageType messageType) => messageType switch
    {
        SyncMessageType.SyncComplete => SyncPhase.Completed,
        SyncMessageType.SyncFailed => SyncPhase.Failed,
        _ => SyncPhase.Syncing,
    };

    protected async Task<bool> PublishInBatchesAsync<T>(
        IEnumerable<T> records,
        TConfig config,
        CancellationToken cancellationToken = default
    ) where T : class
    {
        var array = records.ToArray();
        if (array.Length == 0)
            return true;

        var allSuccessful = true;
        var batchNumber = 1;

        foreach (var batch in array.Chunk(Math.Max(1, config.BatchSize)))
        {
            _logger?.LogDebug(
                "Publishing {RecordType} batch {BatchNumber} with {Count} entries",
                typeof(T).Name,
                batchNumber,
                batch.Length
            );

            if (!await PublishByRouteAsync(batch, config, cancellationToken))
            {
                allSuccessful = false;
                _logger?.LogWarning("Failed to publish {RecordType} batch {BatchNumber}", typeof(T).Name, batchNumber);
            }

            batchNumber++;

            // Small delay between batches to avoid overwhelming the message bus
            await Task.Delay(10, cancellationToken);
        }

        return allSuccessful;
    }

    public virtual Task<SyncResult> SyncDataAsync(
        TConfig config,
        CancellationToken cancellationToken = default,
        DateTime? since = null,
        ISyncProgressReporter? progressReporter = null
    ) =>
        RunWithProgressAsync(
            config,
            progressReporter,
            cancellationToken,
            () => RunBackgroundSyncAsync(config, cancellationToken, since));

    private async Task<SyncResult> RunBackgroundSyncAsync(
        TConfig config,
        CancellationToken cancellationToken,
        DateTime? since
    )
    {
        _logger.LogInformation(
            "Starting background data sync for {ConnectorSource}",
            ConnectorSource
        );
        using var budget = ArmBackfillBudget();
        try
        {
            if (!await EnsureAuthenticatedAsync(config, cancellationToken))
            {
                _logger.LogError("Authentication failed for {ConnectorSource}", ConnectorSource);
                return AuthenticationFailedResult();
            }

            var result = await RunAsync(
                since, null, SupportedDataTypes, scheduled: since is null, config, cancellationToken);

            if (result.Success)
            {
                _logger.LogInformation(
                    "Background sync completed successfully for {ConnectorSource}",
                    ConnectorSource
                );

                foreach (var type in result.ItemsSynced.Keys)
                    if (result.ItemsSynced[type] > 0)
                        _logger.LogInformation(
                            "Synced {Count} {Type} items",
                            result.ItemsSynced[type],
                            type
                        );
            }
            else
            {
                _logger.LogError(
                    "Background sync for {ConnectorSource} failed or had errors: {Errors}",
                    ConnectorSource,
                    string.Join("; ", result.Errors)
                );
            }

            return result;
        }
        // A final refusal that got here was not recorded by its request: EndedByRefusalAsync does.
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            _logger.LogError(
                ex,
                "Unexpected error in background SyncDataAsync for {ConnectorSource}",
                ConnectorSource
            );
            var failed = new SyncResult();
            RecordError(failed, ex, ex.Message);
            return failed;
        }
    }

    /// <summary>
    ///     The scheduled run: <paramref name="run"/> syncs with the resume points it is given. The
    ///     default runs every family from its own point. A connector with its own window policy
    ///     overrides this, and only this, to choose the window (<see cref="ResumePoints.StartingAt"/>)
    ///     and to record what the run covered once it returns. <paramref name="request"/> names the
    ///     data types the run covers: a narrowed one covers only some of them.
    /// </summary>
    protected virtual Task<SyncResult> RunScheduledAsync(
        SyncRequest request,
        ResumePoints resume,
        Func<ResumePoints, Task<SyncResult>> run,
        TConfig config,
        CancellationToken cancellationToken) => run(resume);

    /// <summary>
    ///     The resume points <paramref name="request"/>'s sync reads (<see cref="ResumePoints.Point(ResumeFamily)"/>),
    ///     each of which the base reads once before the run signs in or publishes anything. Declare
    ///     only what this run reads: a point read for nothing is a query on every scheduled run, and
    ///     a read that fails can fail the run (<see cref="RunAsync"/>). <paramref name="request"/> carries the run's
    ///     <see cref="ResumePoints.Scheduled"/> but no points yet.
    /// </summary>
    protected virtual IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TConfig config) => [];

    /// <summary>
    ///     What <see cref="WindowStart"/> reads for <paramref name="key"/>, for a connector to
    ///     declare in <see cref="ResumesFrom"/>.
    /// </summary>
    protected static IEnumerable<ResumeKey> WindowResumesFrom(SyncRequest request, ResumeKey key) =>
        request.Resume.Scheduled ? [key] : [];

    /// <summary>The points the base resolves for the run: <see cref="ResumesFrom"/>, unless the run fetches nothing.</summary>
    private protected virtual IEnumerable<ResumeKey> RunResumesFrom(SyncRequest request, TConfig config) =>
        ResumesFrom(request, config);

    /// <summary>Whether a caller named a bound of the run (<see cref="ResumePoints.Scheduled"/>).</summary>
    private bool _boundedByCaller;

    /// <summary>
    ///     One run: resolves its resume points, then syncs. The request is always a new one, since a
    ///     tenant-wide reset hands the same request to every connector it fans out to and each run
    ///     carries its own <see cref="SyncRequest.Resume"/>.
    /// </summary>
    /// <remarks>
    ///     A point that cannot be read is never read as "nothing stored", which would recrawl and
    ///     republish the family's whole history. A scheduled run's glucose point fails the run before
    ///     it signs in or fetches anything, since the scheduled window has always started there; any
    ///     other point fails when the sync asks for it, inside whatever bounds the family it serves,
    ///     so one family whose point cannot be read does not stop the others.
    /// </remarks>
    private async Task<SyncResult> RunAsync(
        DateTime? from,
        DateTime? to,
        List<SyncDataType> dataTypes,
        bool scheduled,
        TConfig config,
        CancellationToken cancellationToken)
    {
        SyncRequest Request(ResumePoints resume) =>
            new() { From = from, To = to, DataTypes = dataTypes, Resume = resume };

        _boundedByCaller = !scheduled;
        var unresolved = new ResumePoints(scheduled);
        var resume = unresolved.Resolved(await ReadResumePointsAsync(
            RunResumesFrom(Request(unresolved), config), config, cancellationToken), _estimatedPoints.ToHashSet());

        if (scheduled && resume.Holds(ResumeFamily.Glucose))
            _ = resume.Point(ResumeFamily.Glucose);

        return scheduled
            ? await RunScheduledAsync(
                Request(resume),
                resume,
                points => PerformSyncInternalAsync(Request(points), config, cancellationToken),
                config,
                cancellationToken)
            : await PerformSyncInternalAsync(Request(resume), config, cancellationToken);
    }

    /// <summary>
    ///     Reads each point once. A read that fails is kept, for <see cref="ResumePoints.Point(ResumeFamily)"/>
    ///     to rethrow; only the caller's own cancel travels at once.
    /// </summary>
    private async Task<IReadOnlyDictionary<ResumeKey, Task<DateTime?>>> ReadResumePointsAsync(
        IEnumerable<ResumeKey> keys, TConfig config, CancellationToken cancellationToken)
    {
        var points = new Dictionary<ResumeKey, Task<DateTime?>>();
        foreach (var key in keys)
        {
            if (points.ContainsKey(key))
                continue;

            var read = key.TreatmentType is { } type
                    ? CalculateTreatmentSinceTimestampAsync(config, type)
                    : key.Family switch
                    {
                        ResumeFamily.Glucose => CalculateSinceTimestampAsync(config),
                        ResumeFamily.Treatments => CalculateTreatmentSinceTimestampAsync(config),
                        ResumeFamily.StateSpans => CalculateStateSpanSinceTimestampAsync(config),
                        ResumeFamily.DeviceStatus => CalculateDeviceStatusCatchUpSinceAsync(config),
                        ResumeFamily.Activity => CalculateActivityCatchUpSinceAsync(config),
                        _ => throw new ArgumentOutOfRangeException(nameof(keys), key.Family, null),
                    };
            await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if ((read.IsCanceled || read.Exception?.InnerException is OperationCanceledException)
                && cancellationToken.IsCancellationRequested)
                await read;
            points[key] = read;
        }

        return points;
    }

    protected virtual void Dispose(bool disposing)
    {
        // HttpClient is managed by IHttpClientFactory - do not dispose
    }

    private ConnectorSyncReason? _authenticationFailureReason;
    private string? _authenticationFailureDetail;

    /// <summary>
    ///     Records a failed authentication and why, for <see cref="AuthenticationFailedResult"/> to
    ///     report. <paramref name="detail"/> goes to the log and to the stored error message, which the
    ///     web never shows: a person reads only the sentence for <paramref name="reason"/>.
    /// </summary>
    protected void TrackFailedAuthentication(ConnectorSyncReason reason, string? detail = null)
    {
        _authenticationFailureReason = reason;
        _authenticationFailureDetail = detail;
        TrackFailedRequest(detail is null ? reason.ToString() : $"{reason}: {detail}", reason);
    }

    private FetchFailure? _requestFailure;

    /// <summary>
    ///     Why the run's last failed request failed (<see cref="TrackFailedRequest"/>). Read it for a
    ///     fetch that answered with nothing because its request failed.
    /// </summary>
    protected FetchFailure RequestFailure => _requestFailure ?? ConnectorSyncReason.FetchFailed;

    /// <summary>
    ///     Records a request that failed for good. <paramref name="reason"/> goes to the log;
    ///     <paramref name="cause"/> is why, for <see cref="RequestFailure"/>.
    /// </summary>
    protected void TrackFailedRequest(string? reason = null, FetchFailure? cause = null)
    {
        NoteRequestFailure(cause);
        _logger.LogWarning(
            "[{ConnectorSource}] Request failed{Reason}",
            ConnectorSource,
            reason != null ? $": {reason}" : ""
        );
    }

    /// <summary><see cref="TrackFailedRequest"/> for a connector that logs the failure itself.</summary>
    protected void NoteRequestFailure(FetchFailure? cause) => _requestFailure = cause;

    /// <summary>
    ///     Clears a stale <see cref="TrackFailedAuthentication"/> reason so a later refusal in the
    ///     same run does not report a failure the source has since accepted.
    /// </summary>
    protected void TrackSuccessfulRequest()
    {
        _authenticationFailureReason = null;
        _authenticationFailureDetail = null;
    }

    /// <summary>
    ///     Executes an async operation under the shared connector retry loop, tracking success and
    ///     failure. See <see cref="ConnectorRetryLoop.RunAsync{T}"/> for the attempt-budget and
    ///     delay contract.
    /// </summary>
    /// <param name="operation">One attempt. Its result is returned as it is; a failure is an exception it throws.</param>
    /// <param name="reAuthenticateOnUnauthorized">
    ///     Called at most once, on a 401 or a refusal <see cref="RefusesSession"/> recognises, and not when the
    ///     run signs in no more (<see cref="TokenSession"/>). <c>true</c>
    ///     asks at once with the new session, also when no attempt is left.
    /// </param>
    /// <param name="maxRetries">Total attempts, not retries on top of a first try; clamped to a floor of one.</param>
    /// <param name="operationName">Names the operation in log messages; "operation" when null.</param>
    /// <param name="cancellationToken">Cancels the attempts and the delays between them.</param>
    /// <returns><c>default</c> when the operation failed, also when a new session was answered with 401.</returns>
    /// <exception cref="SourceRefusedAccessException">
    ///     The session the operation had just signed in for was refused as well, in a way
    ///     <see cref="RefusesSession"/> recognises.
    /// </exception>
    protected async Task<T?> ExecuteWithRetryAsync<T>(
        Func<Task<T?>> operation,
        Func<Task<bool>>? reAuthenticateOnUnauthorized = null,
        int maxRetries = 3,
        string? operationName = null,
        CancellationToken cancellationToken = default
    )
    {
        var opName = operationName ?? "operation";
        Exception? lastException = null;
        FetchFailure? lastFailure = null;
        var signedInAgain = false;
        var session = reAuthenticateOnUnauthorized is null ? null : RunSession;

        return await ConnectorRetryLoop.RunAsync<T>(
            async (attempt, attempts) =>
            {
                var renewals = session?.Renewals ?? 0;
                try
                {
                    _logger.LogDebug(
                        "[{ConnectorSource}] Executing {Operation} (attempt {Attempt}/{MaxRetries})",
                        ConnectorSource,
                        opName,
                        attempt + 1,
                        attempts
                    );

                    var result = await operation();

                    session?.Served(renewals);
                    TrackSuccessfulRequest();
                    if (result is null)
                        NoteRequestFailure(null);
                    return RetryStep<T>.Complete(result);
                }
                catch (OutboundRefusedException ex) when (ex.IsFinal)
                {
                    TrackRefusedRequest(ex, opName);
                    return RetryStep<T>.Complete(default);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized || RefusesSession(ex))
                {
                    if (!signedInAgain && session?.Overtaken(renewals) == true)
                    {
                        signedInAgain = true;
                        return RetryStep<T>.RetryImmediately;
                    }

                    if (session?.RefusedForGood(renewals, signedInAgain) == true || signedInAgain)
                    {
                        _logger.LogWarning(
                            "[{ConnectorSource}] {Operation} was refused again on a new session: {StatusCode}",
                            ConnectorSource,
                            opName,
                            ex.StatusCode);
                        TrackFailedRequest($"HTTP {ex.StatusCode} on a new session", FetchFailure.Of(ex));
                        if (!RefusesSession(ex))
                            return RetryStep<T>.Complete(default);
                        throw new SourceRefusedAccessException(AccessRefusedMessage, ex);
                    }

                    if (reAuthenticateOnUnauthorized is null)
                    {
                        TrackFailedRequest($"HTTP {ex.StatusCode}", FetchFailure.Of(ex));
                        return RetryStep<T>.Complete(default);
                    }

                    _logger.LogInformation(
                        "[{ConnectorSource}] {Operation} was refused ({StatusCode}); signing in again",
                        ConnectorSource,
                        opName,
                        ex.StatusCode);

                    if (await reAuthenticateOnUnauthorized())
                    {
                        signedInAgain = true;
                        return RetryStep<T>.RetryImmediately;
                    }

                    TrackFailedRequest($"HTTP {ex.StatusCode} and re-authentication failed", SignInFailure);
                    return RetryStep<T>.Complete(default);
                }
                catch (HttpRequestException ex) when (HttpResponseExtensions.IsRetryableStatusCode(ex.StatusCode))
                {
                    lastException = ex;
                    lastFailure = FetchFailure.Of(ex);
                    _logger.LogWarning(
                        "[{ConnectorSource}] Retryable error during {Operation} (attempt {Attempt}): {StatusCode}",
                        ConnectorSource,
                        opName,
                        attempt + 1,
                        ex.StatusCode
                    );

                    return RetryStep<T>.RetryAfterDelay;
                }
                catch (HttpRequestException ex)
                {
                    _logger.LogError(
                        ex,
                        "[{ConnectorSource}] Non-retryable HTTP error during {Operation}: {StatusCode}",
                        ConnectorSource,
                        opName,
                        ex.StatusCode
                    );
                    TrackFailedRequest($"HTTP {ex.StatusCode}", FetchFailure.Of(ex));
                    return RetryStep<T>.Complete(default);
                }
                catch (JsonException ex)
                {
                    _logger.LogError(
                        ex,
                        "[{ConnectorSource}] JSON parsing error during {Operation}",
                        ConnectorSource,
                        opName
                    );
                    TrackFailedRequest("JSON parsing error", FetchFailure.Of(ex));
                    return RetryStep<T>.Complete(default);
                }
                catch (OperationCanceledException ex) when (CallerCancellation.IsTimeout(ex, cancellationToken))
                {
                    lastException = ex;
                    lastFailure = FetchFailure.Of(ex);
                    _logger.LogWarning(
                        "[{ConnectorSource}] {Operation} timed out (attempt {Attempt})",
                        ConnectorSource,
                        opName,
                        attempt + 1
                    );

                    return RetryStep<T>.RetryAfterDelay;
                }
                catch (OperationCanceledException ex) when (!CallerCancellation.IsTimeout(ex, cancellationToken))
                {
                    _logger.LogInformation(
                        "[{ConnectorSource}] {Operation} was cancelled",
                        ConnectorSource,
                        opName
                    );
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "[{ConnectorSource}] Unexpected error during {Operation}",
                        ConnectorSource,
                        opName
                    );
                    TrackFailedRequest($"Unexpected error: {ex.Message}", FetchFailure.Of(ex));
                    return RetryStep<T>.Complete(default);
                }
            },
            RetryDelayStrategy,
            maxRetries,
            attempts =>
            {
                TrackFailedRequest($"All {attempts} attempts failed", lastFailure);
                _logger.LogError(
                    "[{ConnectorSource}] {Operation} failed after {MaxRetries} attempts",
                    ConnectorSource,
                    opName,
                    attempts
                );

                if (lastException != null)
                    throw lastException;

                return default;
            },
            cancellationToken
        );
    }

    /// <summary>The session the run's requests are sent with, for a connector that signs in for one.</summary>
    private protected virtual TokenSession? RunSession => null;

    /// <summary>
    ///     Whether <paramref name="ex"/> is the source refusing the session that sent the request,
    ///     answered with a status other than 401, which always is one.
    ///     <see cref="ExecuteWithRetryAsync{T}"/> then signs in once and retries, and a refusal of the
    ///     new session is no longer about the session.
    /// </summary>
    /// <remarks>
    ///     A source can answer a request with an expired session the way it answers one it may not
    ///     read: Tidepool's data endpoint gives both 403. Signing in once tells the two apart.
    /// </remarks>
    protected virtual bool RefusesSession(HttpRequestException ex) => false;

    /// <summary>
    ///     What the tenant is told when the source refuses a new session as well (see
    ///     <see cref="RefusesSession"/>). The sign-in worked, so the account cannot see the data asked for.
    /// </summary>
    protected virtual string AccessRefusedMessage =>
        $"{ServiceName} accepted the sign-in but refused access to the data.";

    protected async Task<HttpResponseMessage> SendWithHeadersAsync(
        HttpMethod method,
        string url,
        Dictionary<string, string>? additionalHeaders = null,
        HttpContent? content = null,
        CancellationToken cancellationToken = default
    )
    {
        using var request = new HttpRequestMessage(method, url);

        if (additionalHeaders != null)
            foreach (var header in additionalHeaders)
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);

        if (content != null)
            request.Content = content;

        return await _httpClient.SendAsync(request, cancellationToken);
    }

    protected Task<HttpResponseMessage> GetWithHeadersAsync(
        string url,
        Dictionary<string, string>? additionalHeaders = null,
        CancellationToken cancellationToken = default
    )
    {
        return SendWithHeadersAsync(
            HttpMethod.Get,
            url,
            additionalHeaders,
            null,
            cancellationToken
        );
    }

    protected Task<HttpResponseMessage> PostWithHeadersAsync(
        string url,
        HttpContent? content = null,
        Dictionary<string, string>? additionalHeaders = null,
        CancellationToken cancellationToken = default
    )
    {
        return SendWithHeadersAsync(
            HttpMethod.Post,
            url,
            additionalHeaders,
            content,
            cancellationToken
        );
    }

    protected async Task<T?> DeserializeResponseAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken = default
    )
    {
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        return JsonSerializer.Deserialize<T>(content, JsonDefaults.CaseInsensitive);
    }

}
