using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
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
    /// each batch once the next is read. The months beside a month are context for it.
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
            // The other half of a meal can be on the other side of either end, and so can an event beside that half.
            var needCarbs = activeTypes.Contains(SyncDataType.CarbIntake);
            var mealWindow = needCarbs ? TimeSpan.FromMilliseconds(2 * MyLifeTimeConstants.CarbSuppressionWindowMs) : TimeSpan.Zero;
            var overallSince = TimeBounds.Earlier(
                glucoseSince, treatmentSince - (needStateSpans ? TempBasal.MaxDuration : mealWindow));
            var until = (request.To ?? Clock.GetUtcNow().UtcDateTime) + mealWindow;

            var glucoseSinceTicks = Ticks(glucoseSince);
            var treatmentSinceTicks = Ticks(treatmentSince);
            var endTicks = request.To is { } to ? Ticks(to) : long.MaxValue;
            bool InRange(MyLifeEvent ev, long sinceTicks) => ev.EventDateTime >= sinceTicks && ev.EventDateTime <= endTicks;

            // mylife can mark an event of any age as deleted, so a run with no end looks at all it reads.
            bool Deletes(MyLifeEvent ev, long sinceTicks) => ev.Deleted && (request.To is null || InRange(ev, sinceTicks));

            // Stream month by month
            var months = syncService.FetchEventsPerMonthAsync(
                session.ServiceUrl,
                session.AuthToken,
                session.PatientId,
                overallSince,
                until,
                cancellationToken);
            await foreach (var (batch, earlier, later, laterFailed) in WithNeighboursAsync(months, cancellationToken))
            {
                // SensorGlucose — filter by glucose since, publish inline (needs stamping)
                if (needGlucose)
                {
                    var sgList = eventProcessor
                        .MapSensorGlucose(batch.Events.Where(e => InRange(e, glucoseSinceTicks)))
                        .ToList();

                    await PublishRecordTypeAsync(result, activeTypes,
                        sgList, config, cancellationToken, batch.Month);

                    await DeleteGoneReadingsAsync(
                        batch.Events,
                        ev => MyLifeSensorGlucoseMapper.IsReading(ev) && Deletes(ev, glucoseSinceTicks),
                        cancellationToken);
                }

                // Shared treatment filtering and context for records + state spans
                if (needRecords || needStateSpans)
                {
                    var treatmentEvents = batch.Events
                        .Where(e => InRange(e, treatmentSinceTicks))
                        .ToList();

                    var treatmentContext = MyLifeContext.Create(
                        batch.Events,
                        config.EnableMealCarbConsolidation,
                        earlier,
                        later,
                        endTicks);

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
                        var mealEvents = needCarbs
                            ? MealEvents.ToDecide(
                                batch.Events, earlier, later,
                                ev => InRange(ev, treatmentSinceTicks) || Deletes(ev, treatmentSinceTicks),
                                Ticks(MonthOf(overallSince)),
                                Ticks((laterFailed ? MonthOf(batch) : MonthOf(until)).AddMonths(1)))
                            : [];
                        var meals = eventProcessor.MapRecords(
                            [.. mealEvents.Where(ev => ev.EventDateTime <= endTicks)], treatmentContext);

                        // A bolus stored before its carbs were read joins their group when it is sent again.
                        var ofEarlierMeals = meals.Boluses.Where(bolus =>
                            Ticks(bolus.Timestamp) < treatmentSinceTicks
                            && meals.CarbIntakes.Any(carbs => carbs.CorrelationId is { } group && group == bolus.CorrelationId));

                        // Before the carbs, of which an entry stands in for those of a bolus that is gone, and the reverse.
                        await DeleteGoneTreatmentsAsync(
                            batch.Events, ev => Deletes(ev, treatmentSinceTicks), activeTypes, treatmentContext, cancellationToken);
                        await PublishRecordTypeAsync(result, activeTypes,
                            [.. ofEarlierMeals, .. records.Boluses], config, cancellationToken, monthCtx);
                        await PublishMealCarbsAsync(
                            result, activeTypes, mealEvents, meals.CarbIntakes, treatmentContext, config, monthCtx, cancellationToken);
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
                        // What starts after the range still ends the last span in it.
                        var withoutRate = new List<MyLifeEvent>();
                        var tempBasals = MyLifeStateSpanMapper
                            .MapTempBasals(
                                [.. batch.Events.Where(e => e.EventDateTime >= treatmentSinceTicks)], treatmentContext, withoutRate)
                            .Where(basal => Ticks(basal.StartTimestamp) <= endTicks)
                            .ToList();
                        withoutRate.RemoveAll(ev => ev.EventDateTime > endTicks);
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
    ///     Publishes <paramref name="carbs"/>, with the entries of <paramref name="mealEvents"/> that repeat those of a
    ///     bolus: an earlier sync can have stored them, before it read the bolus.
    /// </summary>
    private Task<bool> PublishMealCarbsAsync(
        SyncResult result, HashSet<SyncDataType> activeTypes, List<MyLifeEvent> mealEvents, List<CarbIntake> carbs,
        MyLifeContext context, MyLifeConnectorConfiguration config, string month, CancellationToken cancellationToken)
    {
        var bolusesOf = context.BolusesHoldingEntry.ToDictionary(
            entry => MyLifeFactory.TreatmentId(entry.Key),
            entry => (IReadOnlyList<MealBolus>)
                [.. entry.Value.Select(bolus => new MealBolus(MyLifeFactory.TreatmentId(bolus.Key), bolus.NamesCarbs))]);
        var repeated = mealEvents
            .Where(ev => context.RepeatedCarbEntries.Contains(MyLifeMapperHelpers.BuildEventKey(ev)))
            .Select(ev => CarbIntakeHandler.RecordOf(ev, context))
            .OfType<CarbIntake>();
        return PublishRecordTypeAsync(result, activeTypes,
            [.. carbs, .. repeated], config, cancellationToken, month,
            publish: (publisher, records, source, origin, ct) =>
                publisher.Treatments.PublishMealCarbsAsync(records, bolusesOf, source, origin, ct));
    }

    /// <summary>Deletes the glucose readings of the <paramref name="gone"/> events that are stored.</summary>
    private async Task DeleteGoneReadingsAsync(
        IReadOnlyList<MyLifeEvent> events, Func<MyLifeEvent, bool> gone, CancellationToken cancellationToken)
    {
        var keys = GoneKeys(events, gone);
        if (keys.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return;

        // A delete that finds nothing is announced as a write all the same, and mylife sends the event in every read.
        var stored = await publisher.Glucose.GetStoredEntryIdsAsync(
            ConnectorSource,
            MyLifeMapperHelpers.FromInstantTicks(keys.Values.Min()).UtcDateTime,
            MyLifeMapperHelpers.FromInstantTicks(keys.Values.Max()).UtcDateTime,
            cancellationToken);
        var ids = keys.Keys.Select(MyLifeFactory.ReadingId).Where(stored.ContainsKey).ToHashSet();
        if (ids.Count > 0)
            LogDeleted(await publisher.Glucose.DeleteEntriesAsync(ConnectorSource, ids, cancellationToken));
    }

    /// <summary>
    ///     Deletes the records of the <paramref name="gone"/> events whose type this run syncs. A temp basal has an id of
    ///     another shape and is left to the reconcile of its window: deleting one from before it would leave its time
    ///     with no rate. A bolus can hold the carbs of an entry that is still there, so a run that does not store carbs
    ///     leaves it.
    /// </summary>
    private async Task DeleteGoneTreatmentsAsync(
        IReadOnlyList<MyLifeEvent> events, Func<MyLifeEvent, bool> gone, HashSet<SyncDataType> activeTypes,
        MyLifeContext context, CancellationToken cancellationToken)
    {
        var keys = GoneKeys(events, ev => gone(ev) && TypesOf(ev).Any(activeTypes.Contains));
        if (!activeTypes.Contains(SyncDataType.CarbIntake))
        {
            foreach (var bolus in context.BolusesHoldingEntry.Values.SelectMany(boluses => boluses))
                keys.Remove(bolus.Key);
        }

        if (keys.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return;

        LogDeleted(await publisher.Treatments.DeleteTreatmentsAsync(
            ConnectorSource,
            keys.Keys.SelectMany(key => new[] { MyLifeFactory.TreatmentId(key), MyLifeFactory.SiteChangeId(key) }).ToHashSet(),
            cancellationToken));

        static SyncDataType[] TypesOf(MyLifeEvent ev) => ev.EventTypeId switch
        {
            _ when MyLifeSensorGlucoseMapper.IsReading(ev) => [],
            _ when BolusHandler.IsBolus(ev) => [SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.BolusCalculations],
            MyLifeEventType.CarbCorrection => [SyncDataType.CarbIntake],
            MyLifeEventType.ManualGlucose => [SyncDataType.ManualBG],
            MyLifeEventType.Alert => [SyncDataType.Notes],
            MyLifeEventType.Indication => [SyncDataType.Notes, SyncDataType.DeviceEvents],
            _ => [SyncDataType.DeviceEvents],
        };
    }

    /// <summary>The keys of the <paramref name="gone"/> events, each with its time, but for one mylife also sends live.</summary>
    private static Dictionary<string, long> GoneKeys(IReadOnlyList<MyLifeEvent> events, Func<MyLifeEvent, bool> gone)
    {
        var keys = events.Where(gone)
            .DistinctBy(MyLifeMapperHelpers.BuildEventKey)
            .ToDictionary(MyLifeMapperHelpers.BuildEventKey, ev => ev.EventDateTime);
        if (keys.Count > 0)
        {
            foreach (var ev in events.Where(ev => !ev.Deleted))
                keys.Remove(MyLifeMapperHelpers.BuildEventKey(ev));
        }

        return keys;
    }

    private void LogDeleted(int count)
    {
        if (count > 0)
            _logger.LogInformation(
                "[{ConnectorSource}] Deleted {Count} records that mylife no longer holds", ConnectorSource, count);
    }

    /// <summary>
    ///     Each month with the months read before and after it. A month is handed on before the failure of the next one
    ///     is thrown, so what was read of it is stored.
    /// </summary>
    private static async IAsyncEnumerable<(MyLifeMonthBatch Month, IReadOnlyList<MyLifeEvent> Earlier, IReadOnlyList<MyLifeEvent> Later, bool LaterFailed)>
        WithNeighboursAsync(
            IAsyncEnumerable<MyLifeMonthBatch> months, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var read = months.GetAsyncEnumerator(cancellationToken);
        IReadOnlyList<MyLifeEvent> earlier = [];
        var month = await read.MoveNextAsync() ? read.Current : null;
        while (month is not null)
        {
            MyLifeMonthBatch? next = null;
            ExceptionDispatchInfo? failure = null;
            try
            {
                next = await read.MoveNextAsync() ? read.Current : null;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }

            yield return (month, earlier, next?.Events ?? [], failure is not null);
            failure?.Throw();
            earlier = month.Events;
            month = next;
        }
    }

    /// <summary>The time as mylife counts it: ticks since 1970.</summary>
    private static long Ticks(DateTime time) => time.ToMills() * 10_000;

    private static DateTime MonthOf(DateTime time) => new(time.Year, time.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime MonthOf(MyLifeMonthBatch batch) =>
        DateTime.ParseExact(
            batch.Month, "yyyyMM", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
