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
using Nocturne.Core.Contracts.V4;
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
    ///     The run starts at the earlier of the points of the families it reads, a range too
    ///     (<see cref="BaseConnectorService{TConfig}.GaplessWindowStart"/>).
    /// </summary>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, MyLifeConnectorConfiguration config) =>
        Families(ResolveActiveTypes(request, config), config).Keys.Select(family => (ResumeKey)family);

    /// <summary>
    ///     The families a run asked for <paramref name="activeTypes"/> reads, each with all of its types that are
    ///     switched on.
    /// </summary>
    private Dictionary<ResumeFamily, HashSet<SyncDataType>> Families(
        HashSet<SyncDataType> activeTypes, MyLifeConnectorConfiguration config)
    {
        var families = new Dictionary<ResumeFamily, HashSet<SyncDataType>>();
        if (activeTypes.Contains(SyncDataType.Glucose))
            families[ResumeFamily.Glucose] = [SyncDataType.Glucose];
        if (activeTypes.Overlaps(TreatmentTypes))
            families[ResumeFamily.Treatments] = [.. EnabledTypes(config).Intersect(TreatmentTypes)];
        return families;
    }

    /// <summary>The treatment types stored as records of their own; the temp basals come under state spans.</summary>
    private static readonly SyncDataType[] RecordTypes =
    [
        SyncDataType.ManualBG, SyncDataType.Boluses, SyncDataType.CarbIntake,
        SyncDataType.BolusCalculations, SyncDataType.Notes, SyncDataType.DeviceEvents,
    ];

    /// <summary>The types that share the treatment point.</summary>
    private static readonly SyncDataType[] TreatmentTypes = [.. RecordTypes, SyncDataType.StateSpans];

    /// <summary>
    ///     Which treatment types the run stores, and from when. The types share one resume point, so a run
    ///     narrowed to some of them moves it for all: the others that are switched on are stored from that
    ///     point on, out of the same months.
    /// </summary>
    private List<(HashSet<SyncDataType> Types, DateTime Since)> TreatmentReads(
        SyncRequest request, HashSet<SyncDataType> asked, MyLifeConnectorConfiguration config)
    {
        HashSet<SyncDataType> own = [.. asked.Intersect(TreatmentTypes)];
        if (own.Count == 0)
            return [];

        HashSet<SyncDataType> enabled = [.. EnabledTypes(config).Intersect(TreatmentTypes)];
        var since = ConcreteGaplessWindowStart(request, ResumeFamily.Treatments);
        var point = request.Resume.Point(ResumeFamily.Treatments) ?? since;
        if (since >= point || own.SetEquals(enabled))
            return [(enabled, since)];
        return request.To <= point ? [(own, since)] : [(own, since), ([.. enabled.Except(own)], point)];
    }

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

            if (await KeepPersonAsync(
                    new ListedPerson(session.PatientId, session.PatientEmail),
                    named: !string.IsNullOrWhiteSpace(config.PatientId), cancellationToken) is { } other)
            {
                RecordFetchFailure(result, "The mylife account now lists a different person", other);
                return result;
            }

            var families = Families(activeTypes, config);
            var readThrough = await ReadThroughAsync(session.PatientId, cancellationToken);
            ResumeFromReadThrough(request, families, readThrough, orNewestRecord: true);
            var heldBefore = await HeldStartsAsync(session.PatientId, cancellationToken);
            ResumeFromHeldStarts(request, families.Keys, heldBefore);

            // Determine which categories are needed
            var needGlucose = activeTypes.Contains(SyncDataType.Glucose);

            // MyLife streams the source month by month, so every bound below has to be concrete.
            var glucoseSince = needGlucose ? ConcreteGaplessWindowStart(request, ResumeFamily.Glucose) : (DateTime?)null;
            var treatmentReads = TreatmentReads(request, activeTypes, config);

            // A rate or a temp basal program from before the window can still run in it, and says what the basal
            // events in it are. The source answers in months, so this reads one more only on the first day of one.
            // The other half of a meal can be on the other side of either end.
            static TimeSpan MealWindow(HashSet<SyncDataType> types) => types.Contains(SyncDataType.CarbIntake)
                ? TimeSpan.FromMilliseconds(MyLifeTimeConstants.CarbSuppressionWindowMs)
                : TimeSpan.Zero;
            var overallSince = treatmentReads.Aggregate(glucoseSince, (since, read) => TimeBounds.Earlier(
                since, read.Since - (read.Types.Contains(SyncDataType.StateSpans) ? TempBasal.MaxDuration : MealWindow(read.Types))));
            var until = (request.To ?? Clock.GetUtcNow().UtcDateTime)
                + treatmentReads.Select(read => MealWindow(read.Types)).DefaultIfEmpty().Max();

            var glucoseSinceTicks = Ticks(glucoseSince ?? DateTime.MaxValue);
            var endTicks = request.To is { } to ? Ticks(to) : long.MaxValue;
            bool InRange(MyLifeEvent ev, long sinceTicks) => ev.EventDateTime >= sinceTicks && ev.EventDateTime <= endTicks;

            // mylife can mark an event of any age as deleted, so a run with no end looks at all it reads.
            bool Deletes(MyLifeEvent ev, long sinceTicks) => ev.Deleted && (request.To is null || InRange(ev, sinceTicks));

            var months = overallSince is { } firstMonth
                ? syncService.FetchEventsPerMonthAsync(
                    session.ServiceUrl,
                    session.AuthToken,
                    session.PatientId,
                    firstMonth,
                    until,
                    cancellationToken)
                : AsyncEnumerable.Empty<MyLifeMonthBatch>();
            var unreadDualFields = new SortedSet<string>(StringComparer.Ordinal);
            var nowTicks = Ticks(Clock.GetUtcNow().UtcDateTime);
            var newestTicks = 0L;
            var held = heldBefore;
            var passedOver = new List<Exception>();
            try
            {
                await foreach (var (batch, earlier, later, earlierUnread, laterUnread) in WithNeighboursAsync(
                    months, request.From, passedOver, cancellationToken))
                {
                    // Before the month is stored, since a run that ends in it has stored some types and others not at all.
                    if (result.Success)
                        await HoldAsync(family => TimeBounds.Later(request.Resume.Point(family)!.Value, MonthOf(batch)));

                    newestTicks = batch.Events.Select(ev => ev.EventDateTime).Where(at => at <= nowTicks).Append(newestTicks).Max();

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

                    foreach (var (types, since) in treatmentReads)
                        await PublishTreatmentsAsync(types, since, batch, earlier, later, earlierUnread, laterUnread);

                    // The next sync does not need this month again when only the one after it could not be read, but for
                    // its last meals: the other half of one can be in that month.
                    if (result.Success && laterUnread)
                        await MoveHoldAsync(family => TimeBounds.Later(
                            request.Resume.Point(family)!.Value,
                            MonthOf(batch).AddMonths(1).AddMilliseconds(-MyLifeTimeConstants.CarbSuppressionWindowMs)));
                }

                // A range can end before the newest stored record, so it moves an earlier hold only to its own end.
                if (result.Success)
                    await MoveHoldAsync(family => request.To is { } end && heldBefore.TryGetValue(family, out var before)
                        ? TimeBounds.Later(before, end)
                        : null);
            }
            finally
            {
                passedOver.ForEach(fault => RecordSyncError(result, fault));
            }

            // One family can reach mylife days after another, so what was read counts only to a week before the newest event.
            var through = MyLifeMapperHelpers.FromInstantTicks(newestTicks).UtcDateTime.AddDays(-7);
            if (request.To is null && result.Success && newestTicks > 0)
                await RememberReadThroughAsync(
                    session.PatientId, families, through, readThrough, cancellationToken);

            if (unreadDualFields.Count > 0)
                _logger.LogInformation(
                    "[{ConnectorSource}] Fields of dual boluses that are not read: {Fields}",
                    ConnectorSource, string.Join(", ", unreadDualFields));

            // Publish Profile records and profile activations from pump settings
            // (one SOAP call, two derived data shapes).
            if (activeTypes.Contains(SyncDataType.Profiles))
            {
                var readouts = await FetchPumpSettingsReadoutsAsync(cancellationToken);

                var unreadableNames = MyLifePumpSettingsMapper.UnreadableProgramNames(readouts);
                var storedVersions = unreadableNames.Count > 0 && Publisher is { IsAvailable: true } publisher
                    ? await publisher.Metadata.GetStoredBasalSchedulesAsync(ConnectorSource, unreadableNames, cancellationToken)
                    : [];
                var unreadablePrograms = new List<UnreadRecord>();
                var profiles = MyLifePumpSettingsMapper.MapToProfiles(readouts, storedVersions, unreadablePrograms);
                unreadablePrograms.ForEach(Unread.AddLeftOut);
                if (MyLifePumpSettingsMapper.NewestWithPrograms(readouts) is not null)
                    Unread.AddReadAll(UnreadRecordKind.BasalProgram);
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

            Task MoveHoldAsync(Func<ResumeFamily, DateTime?> startOf) => WriteStateBestEffortAsync(
                "record where the next sync has to start", () => HoldAsync(startOf), cancellationToken);

            async Task HoldAsync(Func<ResumeFamily, DateTime?> startOf)
            {
                var next = held.Where(start => !families.ContainsKey(start.Key)).ToDictionary();
                foreach (var family in families.Keys)
                    if (startOf(family) is { } start)
                        next[family] = start;
                if (next.Count == held.Count && !next.Except(held).Any())
                    return;

                await HoldStartsAsync(session.PatientId, next, cancellationToken);
                held = next;
            }

            async Task PublishTreatmentsAsync(
                HashSet<SyncDataType> types, DateTime since, MyLifeMonthBatch batch,
                IReadOnlyList<MyLifeEvent> earlier, IReadOnlyList<MyLifeEvent> later, bool earlierUnread, bool laterUnread)
            {
                var sinceTicks = Ticks(since);
                var treatmentEvents = batch.Events
                    .Where(e => InRange(e, sinceTicks))
                    .ToList();

                var treatmentContext = MyLifeContext.Create(
                    batch.Events,
                    config.EnableMealCarbConsolidation,
                    earlier,
                    later,
                    endTicks,
                    ev => Deletes(ev, sinceTicks));

                // Treatment records
                if (types.Overlaps(RecordTypes))
                {
                    var records = eventProcessor.MapRecords(treatmentEvents, treatmentContext);
                    if (types.Contains(SyncDataType.Boluses))
                        unreadDualFields.UnionWith(records.UnreadDualBolusFields);

                    if (types.Contains(SyncDataType.Boluses)
                        && Unread.Take(
                            UnreadRecordKind.Insulin,
                            [.. records.BolusEvents, .. BolusHandler.DeletedRecordsOf([.. batch.Events])]) is > 0 and var withoutAmount)
                        _logger.LogWarning(
                            "[{ConnectorSource}] Left out {Count} boluses of {Month} with no amount that can be read",
                            ConnectorSource, withoutAmount, batch.Month);

                    var monthCtx = batch.Month;
                    var mealEvents = types.Contains(SyncDataType.CarbIntake)
                        ? MealEvents.ToDecide(
                            batch.Events, earlier, later,
                            ev => InRange(ev, sinceTicks) || Deletes(ev, sinceTicks),
                            Ticks(earlierUnread ? MonthOf(batch) : MonthOf(overallSince!.Value)),
                            Ticks((laterUnread ? MonthOf(batch) : MonthOf(until)).AddMonths(1)))
                        : [];
                    var meals = eventProcessor.MapRecords(
                        [.. mealEvents.Where(ev => ev.EventDateTime <= endTicks)], treatmentContext);

                    // A bolus stored before its carbs were read joins their group when it is sent again.
                    var ofEarlierMeals = meals.Boluses.Where(bolus =>
                        Ticks(bolus.Timestamp) < sinceTicks
                        && meals.CarbIntakes.Any(carbs => carbs.CorrelationId is { } group && group == bolus.CorrelationId));

                    await PublishRecordTypeAsync(result, types,
                        [.. ofEarlierMeals, .. records.Boluses], config, cancellationToken, monthCtx);
                    var carbsStand = await PublishMealCarbsAsync(
                        result, types, mealEvents, meals.CarbIntakes, endTicks, treatmentContext, config, monthCtx, cancellationToken);

                    // Only once the carbs that take the place of those deleted here are stored.
                    if (carbsStand)
                        await DeleteGoneTreatmentsAsync(
                            batch.Events, ev => Deletes(ev, sinceTicks), types, treatmentContext, cancellationToken);
                    await PublishRecordTypeAsync(result, types,
                        records.BGChecks, config, cancellationToken, monthCtx);
                    await PublishRecordTypeAsync(result, types,
                        records.BolusCalculations, config, cancellationToken, monthCtx);
                    await PublishRecordTypeAsync(result, types,
                        records.Notes, config, cancellationToken, monthCtx);
                    await PublishRecordTypeAsync(result, types,
                        records.DeviceEvents, config, cancellationToken, monthCtx);
                }

                // TempBasal state spans
                if (types.Contains(SyncDataType.StateSpans))
                {
                    // What starts after the range still ends the last span in it.
                    var withoutRate = new List<MyLifeEvent>();
                    var tempBasals = MyLifeStateSpanMapper
                        .MapTempBasals(
                            [.. batch.Events.Where(e => e.EventDateTime >= sinceTicks)], treatmentContext, withoutRate)
                        .Where(basal => Ticks(basal.StartTimestamp) <= endTicks)
                        .ToList();
                    withoutRate.RemoveAll(ev => ev.EventDateTime > endTicks);
                    Unread.Take(
                        UnreadRecordKind.Insulin,
                        MyLifeStateSpanMapper.BasalRecordsOf([.. batch.Events], sinceTicks, endTicks, withoutRate));
                    if (withoutRate.Count > 0)
                        _logger.LogWarning(
                            "[{ConnectorSource}] {Count} basal events of {Month} have no rate or amount that can be read",
                            ConnectorSource, withoutRate.Count, batch.Month);

                    await PublishRecordTypeAsync(result, types,
                        tempBasals, config, cancellationToken, batch.Month, dataType: SyncDataType.StateSpans);
                }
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
    ///     bolus: they are stored in its place when a person touched them.
    /// </summary>
    /// <returns>False when the store did not take the carbs.</returns>
    private async Task<bool> PublishMealCarbsAsync(
        SyncResult result, HashSet<SyncDataType> activeTypes, List<MyLifeEvent> mealEvents, List<CarbIntake> carbs, long endTicks,
        MyLifeContext context, MyLifeConnectorConfiguration config, string month, CancellationToken cancellationToken)
    {
        List<CarbIntake> records =
        [
            .. carbs,
            .. mealEvents
                .Where(ev => ev.EventDateTime <= endTicks
                    && context.RepeatedCarbEntries.Contains(MyLifeMapperHelpers.BuildEventKey(ev)))
                .Select(ev => CarbIntakeHandler.RecordOf(ev, context))
                .OfType<CarbIntake>(),
        ];
        var decided = mealEvents.Where(BolusHandler.IsBolus).Select(MyLifeMapperHelpers.BuildEventKey)
            .Select(MyLifeFactory.TreatmentId).Concat(records.Select(record => record.LegacyId!)).ToHashSet();
        List<MealEntry> entries =
        [
            .. context.MealEntries.Values.Where(entry =>
                decided.Contains(entry.LegacyId) || entry.Boluses.Any(bolus => decided.Contains(bolus.LegacyId))),
        ];

        if (records.Count == 0 && entries.Count > 0 && activeTypes.Contains(SyncDataType.CarbIntake)
            && Publisher is { IsAvailable: true } publisher)
        {
            // An entry that is gone can leave carbs under its bolus with nothing to write.
            var settled = await publisher.Treatments.PublishMealCarbsAsync(
                records, entries, ConnectorSource, WriteOrigin.Live, cancellationToken);
            RecordPublishOutcome(result, SyncDataType.CarbIntake, 0, settled, month);
            return settled;
        }

        var published = await PublishRecordTypeAsync(result, activeTypes,
            records, config, cancellationToken, month,
            publish: (to, given, source, origin, ct) =>
                to.Treatments.PublishMealCarbsAsync(given, entries, source, origin, ct));
        return published || records.Count == 0 || !activeTypes.Contains(SyncDataType.CarbIntake);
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
    ///     with no rate. The carbs of a bolus can be those of an entry that is still there, so a run that does not store
    ///     carbs leaves them.
    /// </summary>
    private async Task DeleteGoneTreatmentsAsync(
        IReadOnlyList<MyLifeEvent> events, Func<MyLifeEvent, bool> gone, HashSet<SyncDataType> activeTypes,
        MyLifeContext context, CancellationToken cancellationToken)
    {
        var keys = GoneKeys(events, ev => gone(ev) && TypesOf(ev).Any(activeTypes.Contains));
        if (keys.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return;

        var ids = keys.Keys.SelectMany(key => new[] { MyLifeFactory.TreatmentId(key), MyLifeFactory.SiteChangeId(key) }).ToHashSet();
        if (!activeTypes.Contains(SyncDataType.CarbIntake))
        {
            var holding = context.MealEntries.Values.Where(entry => !entry.Deleted)
                .SelectMany(entry => entry.Boluses).Select(bolus => bolus.LegacyId).Where(ids.Remove).ToHashSet();
            if (holding.Count > 0)
                LogDeleted(await publisher.Treatments.DeleteBolusesAsync(ConnectorSource, holding, cancellationToken));
        }

        if (ids.Count > 0)
            LogDeleted(await publisher.Treatments.DeleteTreatmentsAsync(ConnectorSource, ids, cancellationToken));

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
    ///     is thrown, so what was read of it is stored. A month that cannot be read is such a failure, so that the next
    ///     sync asks for it again. But one that ends before the <paramref name="from"/> a person gave is added to
    ///     <paramref name="passedOver"/>: that start is the way past a month that stays broken.
    /// </summary>
    private async IAsyncEnumerable<(MyLifeMonthBatch Month, IReadOnlyList<MyLifeEvent> Earlier, IReadOnlyList<MyLifeEvent> Later, bool EarlierUnread, bool LaterUnread)>
        WithNeighboursAsync(
            IAsyncEnumerable<MyLifeMonthBatch> months, DateTime? from, List<Exception> passedOver,
            [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var read = months.GetAsyncEnumerator(cancellationToken);
        MyLifeMonthBatch? earlier = null;
        var month = await NextAsync();
        while (month is not null)
        {
            MyLifeMonthBatch? next = null;
            ExceptionDispatchInfo? failure = null;
            try
            {
                next = await NextAsync();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }

            if (month.Unreadable is null)
                yield return (month, earlier?.Events ?? [], next?.Events ?? [],
                    earlier?.Unreadable is not null, failure is not null || next?.Unreadable is not null);
            failure?.Throw();
            earlier = month;
            month = next;
        }

        async Task<MyLifeMonthBatch?> NextAsync()
        {
            if (!await read.MoveNextAsync())
                return null;

            if (read.Current is { Unreadable: { } fault } unread)
            {
                if (from is not { } start || Ticks(MonthOf(unread).AddMonths(1)) > Ticks(start))
                    throw fault;
                passedOver.Add(fault);
            }

            return read.Current;
        }
    }

    /// <summary>The time as mylife counts it: ticks since 1970.</summary>
    private static long Ticks(DateTime time) => time.ToMills() * 10_000;

    private static DateTime MonthOf(DateTime time) => new(time.Year, time.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime MonthOf(MyLifeMonthBatch batch) =>
        DateTime.ParseExact(
            batch.Month, "yyyyMM", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
