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
using Nocturne.Core.Models;
using TempBasal = Nocturne.Core.Models.V4.TempBasal;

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
    /// Fetches pump settings from MyLife and maps them to Profile records.
    /// </summary>
    public async Task<IEnumerable<Profile>> FetchPumpSettingsProfileAsync(
        CancellationToken cancellationToken)
    {
        var readouts = await FetchPumpSettingsReadoutsAsync(cancellationToken);
        return MyLifePumpSettingsMapper.MapToProfiles(readouts);
    }

    /// <summary>
    ///     The run starts at the earlier of the glucose and treatment points, which only an
    ///     open-ended request reads.
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, MyLifeConnectorConfiguration config) =>
        request.To is null ? [ResumeFamily.Glucose, ResumeFamily.Treatments] : [];

    /// <summary>
    /// Performs sync by streaming one calendar month at a time, mapping and publishing
    /// each batch before moving on. Each month is mapped with the end of the month before as
    /// context, which is fetched for that alone when the run starts in the first day of a month.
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
                result.Success = false;
                result.Errors.Add("MyLife authentication failed; see connector logs for the failing step");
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

            var overallSince = TimeBounds.Earlier(glucoseSince, treatmentSince);
            var now = Clock.GetUtcNow().UtcDateTime;
            var until = request.To ?? now;

            // How much of the end of a month is context for the next
            var overlapMs = Math.Max(
                (long)MyLifeTimeConstants.CarbSuppressionWindowMs,
                (long)config.TempBasalConsolidationWindowMinutes * 60_000);

            var previousTail = new List<MyLifeEvent>();
            var glucoseSinceTicks = glucoseSince.ToMills() * 10_000;
            var treatmentSinceTicks = treatmentSince.ToMills() * 10_000;

            // A temp basal program that started in the month before can run this far into the first month.
            var monthStart = new DateTime(
                treatmentSince.Year, treatmentSince.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var programsEndBefore = monthStart + TempBasal.MaxDuration;
            DateTime? programsUnseenBefore = null;
            if ((needRecords || needStateSpans) && overallSince >= monthStart && treatmentSince < programsEndBefore)
            {
                var monthBefore = await FetchContextMonthAsync(
                    session.ServiceUrl, session.AuthToken, session.PatientId, monthStart.AddMonths(-1), cancellationToken);
                if (monthBefore is null)
                    programsUnseenBefore = programsEndBefore;
                else
                    UpdatePreviousTail(previousTail, monthBefore, overlapMs);
            }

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
                        config.EnableTempBasalConsolidation,
                        config.TempBasalConsolidationWindowMinutes,
                        previousTail,
                        programsUnseenBefore);

                    // Treatment records
                    if (needRecords)
                    {
                        var records = eventProcessor.MapRecords(treatmentEvents, treatmentContext);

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
                UpdatePreviousTail(previousTail, batch.Events, overlapMs);
            }

            // Publish Profile records and profile activations from pump settings
            // (one SOAP call, two derived data shapes).
            if (activeTypes.Contains(SyncDataType.Profiles))
            {
                var readouts = await FetchPumpSettingsReadoutsAsync(cancellationToken);

                var profiles = MyLifePumpSettingsMapper.MapToProfiles(readouts);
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
    ///     The events of a month that is read as context only, or null when it cannot be read. The month the run
    ///     publishes does not wait for it: a failure that also concerns that month fails its own request.
    /// </summary>
    private async Task<IReadOnlyList<MyLifeEvent>?> FetchContextMonthAsync(
        string serviceUrl, string authToken, string patientId, DateTime month, CancellationToken cancellationToken)
    {
        try
        {
            return await syncService.FetchMonthAsync(serviceUrl, authToken, patientId, month, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            _logger.LogWarning(
                ex,
                "[{ConnectorSource}] The month {Month:yyyyMM} could not be read as context; basal at the start of the next month can have an unknown origin",
                ConnectorSource, month);
            return null;
        }
    }

    /// <summary>
    ///     Keeps the end of a month as context for the next. The basal events are kept for the whole month: a temp
    ///     basal program can run for a day, and the rate before it can be older still.
    /// </summary>
    private static void UpdatePreviousTail(
        List<MyLifeEvent> previousTail,
        IReadOnlyList<MyLifeEvent> monthEvents,
        long overlapMs)
    {
        previousTail.Clear();
        if (monthEvents.Count == 0) return;

        var maxTicks = monthEvents.Max(e => e.EventDateTime);
        var overlapTicks = (long)overlapMs * 10_000;
        var cutoff = maxTicks - overlapTicks;
        previousTail.AddRange(monthEvents.Where(e =>
            e.EventDateTime >= cutoff || ManualProgramRates.Reads(e)));
    }
}
