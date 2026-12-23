using System.Net;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Services;

/// <summary>
/// MyLife connector service. Publishes SensorGlucose, Bolus, CarbIntake, BGCheck, Note,
/// DeviceEvent and TempBasal records.
/// </summary>
public class MyLifeConnectorService(
    HttpClient httpClient,
    IConnectorServerResolver<MyLifeConnectorConfiguration> serverResolver,
    ILogger<MyLifeConnectorService> logger,
    IRetryDelayStrategy retryDelayStrategy,
    MyLifeAuthTokenProvider tokenProvider,
    MyLifeEventProcessor eventProcessor,
    IMyLifeSessionCache sessionCache,
    ITenantAccessor tenantAccessor,
    MyLifeSyncService syncService,
    TimeProvider timeProvider,
    IConnectorPublisher? publisher = null
) : TokenConnectorService<MyLifeConnectorConfiguration, MyLifeAuthTokenProvider>(
    httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
{

    public override string ServiceName => "MyLife";

    /// <summary>
    /// Fetches pump settings readouts from MyLife. Returns an empty list when no valid session
    /// is established.
    /// </summary>
    private async Task<IReadOnlyList<MyLifePumpSettingsReadout>> FetchPumpSettingsReadoutsAsync(
        CancellationToken cancellationToken)
    {
        var session = sessionCache.Get(tenantAccessor.TenantId);
        if (session == null
            || string.IsNullOrWhiteSpace(session.ServiceUrl)
            || string.IsNullOrWhiteSpace(session.AuthToken)
            || string.IsNullOrWhiteSpace(session.PatientId))
        {
            return [];
        }

        return await syncService.FetchPumpSettingsAsync(
            session.ServiceUrl,
            session.AuthToken,
            session.PatientId,
            cancellationToken
        );
    }

    /// <summary>
    ///     The run starts at the earlier of the glucose and treatment points, which only an
    ///     open-ended request reads.
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, MyLifeConnectorConfiguration config) =>
        request.To is null ? [ResumeFamily.Glucose, ResumeFamily.Treatments] : [];

    /// <summary>
    /// Performs sync by streaming one calendar month at a time, mapping and publishing
    /// each batch before moving on. The end of a month stays as context for the next.
    /// </summary>
    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        MyLifeConnectorConfiguration config,
        TokenSession tokenSession,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };

        var activeTypes = ResolveActiveTypes(request, config);

        try
        {
            // The sign-in that preceded this sync performed the SOAP login and populated the
            // session cache as a side effect; without it every sync fails with "session not established".
            var session = sessionCache.Get(tenantAccessor.TenantId);
            if (session == null
                || string.IsNullOrWhiteSpace(session.ServiceUrl)
                || string.IsNullOrWhiteSpace(session.AuthToken)
                || string.IsNullOrWhiteSpace(session.PatientId))
            {
                RecordFetchFailure(
                    result,
                    "MyLife authentication failed; see connector logs for the failing step",
                    ConnectorSyncReason.SignInUnavailable);
                _logger.LogWarning(
                    "[{ConnectorSource}] Sync failed: MyLife authentication unsuccessful",
                    ConnectorSource);
                return result;
            }

            // Determine which categories are needed
            var needGlucose = activeTypes.Contains(SyncDataType.Glucose);
            var treatmentSubTypes = new[]
            {
                SyncDataType.ManualBG,
                SyncDataType.Boluses,
                SyncDataType.CarbIntake,
                SyncDataType.BolusCalculations,
                SyncDataType.Notes,
                SyncDataType.DeviceEvents
            };
            var needRecords = treatmentSubTypes.Any(t => activeTypes.Contains(t));
            var needStateSpans = activeTypes.Contains(SyncDataType.StateSpans);

            // MyLife streams the source month by month, so every bound below has to be concrete: a
            // range starts at its From, never null since HistoryStart is set, and a family with
            // nothing stored at its first-sync start.
            var floor = ConcreteFirstSyncStart(config);
            var glucoseSince = ResumeFrom(
                request, () => request.Resume.Point(ResumeFamily.Glucose) ?? floor) ?? floor;
            var treatmentSince = ResumeFrom(
                request, () => request.Resume.Point(ResumeFamily.Treatments) ?? floor) ?? floor;

            // A rate or a temp basal program from before the window can still run in it, and says what the basal
            // events in it are. The source answers in months, so this reads one more only on the first day of one.
            var overallSince = TimeBounds.Earlier(
                glucoseSince, needStateSpans ? treatmentSince - TempBasal.MaxDuration : treatmentSince);
            var now = Clock.GetUtcNow().UtcDateTime;
            var until = request.To ?? now;

            var previousTail = new List<MyLifeEvent>();
            var glucoseSinceTicks = glucoseSince.ToMills() * 10_000;
            var treatmentSinceTicks = treatmentSince.ToMills() * 10_000;

            // Stream month by month
            await foreach (var batch in syncService.FetchEventsPerMonthAsync(
                session.ServiceUrl,
                session.AuthToken,
                session.PatientId,
                overallSince,
                until,
                cancellationToken))
            {
                // SensorGlucose — filter by glucose since, publish inline (needs stamping)
                if (needGlucose)
                {
                    var sgList = eventProcessor
                        .MapSensorGlucose(batch.Events.Where(e => e.EventDateTime >= glucoseSinceTicks))
                        .ToList();

                    await PublishRecordTypeAsync(result, activeTypes,
                        sgList, config, cancellationToken, batch.Month);
                }

                // Shared treatment filtering and context for records + state spans
                if (needRecords || needStateSpans)
                {
                    var treatmentEvents = batch.Events
                        .Where(e => e.EventDateTime >= treatmentSinceTicks)
                        .ToList();

                    var treatmentContext = MyLifeContext.Create(
                        batch.Events,
                        config.EnableMealCarbConsolidation,
                        previousTail);

                    // Treatment records
                    if (needRecords)
                    {
                        var records = eventProcessor.MapRecords(treatmentEvents, treatmentContext);

                        if (records.BolusesWithoutAmount > 0 && activeTypes.Contains(SyncDataType.Boluses))
                        {
                            result.DosesUnreadable += records.BolusesWithoutAmount;
                            _logger.LogWarning(
                                "[{ConnectorSource}] Left out {Count} boluses of {Month} with no amount that can be read",
                                ConnectorSource, records.BolusesWithoutAmount, batch.Month);
                        }

                        var monthCtx = batch.Month;
                        await PublishRecordTypeAsync(result, activeTypes,
                            records.Boluses, config, cancellationToken, monthCtx);
                        await PublishRecordTypeAsync(result, activeTypes,
                            records.CarbIntakes, config, cancellationToken, monthCtx);
                        await PublishRecordTypeAsync(result, activeTypes,
                            records.BGChecks, config, cancellationToken, monthCtx);
                        await PublishRecordTypeAsync(result, activeTypes,
                            records.BolusCalculations, config, cancellationToken, monthCtx);
                        await PublishRecordTypeAsync(result, activeTypes,
                            records.Notes, config, cancellationToken, monthCtx);
                        await PublishRecordTypeAsync(result, activeTypes,
                            records.DeviceEvents, config, cancellationToken, monthCtx);
                    }

                    // TempBasal state spans
                    if (needStateSpans)
                    {
                        var withoutRate = new List<MyLifeEvent>();
                        var tempBasals = MyLifeStateSpanMapper
                            .MapTempBasals(treatmentEvents, treatmentContext, withoutRate).ToList();
                        if (withoutRate.Count > 0)
                        {
                            // Not DosesUnreadable: a person reads that count as doses left out, and these are
                            // stored, with an unknown rate.
                            _logger.LogWarning(
                                "[{ConnectorSource}] {Count} basal events of {Month} have no rate or amount that can be read",
                                ConnectorSource, withoutRate.Count, batch.Month);
                        }

                        await PublishRecordTypeAsync(result, activeTypes,
                            tempBasals, config, cancellationToken, batch.Month, dataType: SyncDataType.StateSpans);
                    }
                }

                // Update overlap tail for next month's context
                UpdatePreviousTail(previousTail, batch.Events);
            }

            // Publish Profile records and profile activations from pump settings
            // (one SOAP call, two derived data shapes).
            if (activeTypes.Contains(SyncDataType.Profiles))
            {
                var readouts = await FetchPumpSettingsReadoutsAsync(cancellationToken);

                var unreadableNames = MyLifePumpSettingsMapper.UnreadableProgramNames(readouts);
                var storedVersions = unreadableNames.Count > 0 && Publisher is { IsAvailable: true } publisher
                    ? await publisher.Metadata.GetStoredBasalSchedulesAsync(ConnectorSource, unreadableNames, cancellationToken)
                    : [];
                var profiles = MyLifePumpSettingsMapper.MapToProfiles(
                    readouts, storedVersions, result.UnreadableBasalPrograms);
                if (unreadableNames.Count > 0)
                    _logger.LogWarning(
                        "[{ConnectorSource}] Left out readings of {Count} basal programs with a rate that cannot be read",
                        ConnectorSource, unreadableNames.Count);

                await PublishRecordTypeAsync(result, activeTypes,
                    profiles, config, cancellationToken);

                var activations = MyLifePumpSettingsMapper.MapToProfileActivations(readouts);
                await PublishRecordTypeAsync(result, activeTypes,
                    activations, config, cancellationToken, "from pump settings");
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            // A token MyLife has already rejected would otherwise stay cached until its nominal
            // 24-hour expiry, failing every sync in between.
            if (ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
                TokenProvider.InvalidateToken();

            RecordSyncError(result, ex);
        }

        return result;
    }

    /// <summary>
    ///     Keeps the end of a month as context for the next. The basal events are kept for the whole month: a temp
    ///     basal program can run for a day, and the rate before it can be older still.
    /// </summary>
    private static void UpdatePreviousTail(
        List<MyLifeEvent> previousTail,
        IReadOnlyList<MyLifeEvent> monthEvents)
    {
        previousTail.Clear();
        if (monthEvents.Count == 0) return;

        var cutoff = monthEvents.Max(e => e.EventDateTime) - MyLifeTimeConstants.CarbSuppressionWindowMs * 10_000L;
        previousTail.AddRange(monthEvents.Where(e =>
            e.EventDateTime >= cutoff
            || e.EventTypeId is MyLifeEventType.TempBasal or MyLifeEventType.BasalRate or MyLifeEventType.Basal));
    }
}
