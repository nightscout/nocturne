using System.Net;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tidepool.Configurations;
using Nocturne.Connectors.Tidepool.Mappers;
using Nocturne.Connectors.Tidepool.Models;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Tidepool.Services;

/// <summary>
///     Connector service for Tidepool data source.
///     Fetches sensor glucose, finger sticks and bolus/food entries, writing V4 models directly.
/// </summary>
public partial class TidepoolConnectorService
    : TokenConnectorService<TidepoolConnectorConfiguration, TidepoolAuthTokenProvider>
{
    private readonly TidepoolSensorGlucoseMapper _sensorGlucoseMapper;
    private readonly TidepoolFingerStickMapper _fingerStickMapper;
    private readonly TidepoolV4TreatmentMapper _v4TreatmentMapper;

    public TidepoolConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<TidepoolConnectorConfiguration> serverResolver,
        ILogger<TidepoolConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        TidepoolAuthTokenProvider tokenProvider,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _sensorGlucoseMapper = new TidepoolSensorGlucoseMapper(logger, ConnectorSource);
        _fingerStickMapper = new TidepoolFingerStickMapper(logger, ConnectorSource);
        _v4TreatmentMapper = new TidepoolV4TreatmentMapper(logger, ConnectorSource);
    }

    public override string ServiceName => "Tidepool";

    /// <summary>
    ///     Tidepool's data endpoint answers a session it no longer honours with 403
    ///     <c>data_cant_view</c>, as it answers a user id the session may not read; it never sends 401.
    /// </summary>
    protected override bool RefusesSession(HttpRequestException ex) => ex.StatusCode == HttpStatusCode.Forbidden;

    protected override string AccessRefusedMessage =>
        "Tidepool accepted the sign-in but refused access to the data. If the shared user ID setting "
        + "has a value, make sure that this account can see that person's data in Tidepool, or clear the setting.";

    protected override bool NeedsSignIn(SyncRequest request, TidepoolConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Count > 0;

    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, TidepoolConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Select(ResumeOf);

    /// <summary>Each type resumes from its own newest record, so none moves past what another has not read.</summary>
    private static ResumeKey ResumeOf(SyncDataType type) =>
        type == SyncDataType.Glucose ? ResumeFamily.Glucose : ResumeKey.Of(type);

    private static readonly SyncDataType[] TreatmentTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake];

    /// <remarks>A reset that re-pulls a type looks back for it again on the next scheduled run.</remarks>
    protected override IReadOnlyDictionary<string, IReadOnlyCollection<SyncDataType>> ResumeStamps { get; } =
        TreatmentTypes.Append(SyncDataType.ManualBG)
            .SelectMany(type => new[] { TidepoolConstants.LookBackReadStamp(type), TidepoolConstants.LookBackAttemptStamp(type) }
                .Select(stamp => KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(stamp, [type])))
            .Append(KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(
                TidepoolConstants.SensorLookBackReadStamp, [SyncDataType.Glucose]))
            .Append(KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(
                TidepoolConstants.SensorLookBackAttemptStamp, [SyncDataType.Glucose]))
            .Append(KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(
                TidepoolConstants.FingerStickHistoryReadStamp, [SyncDataType.ManualBG]))
            .Append(KeyValuePair.Create<string, IReadOnlyCollection<SyncDataType>>(
                TidepoolConstants.FingerStickHistoryAttemptStamp, [SyncDataType.ManualBG]))
            .ToDictionary();

    private Task<DateTime?> LookBackStampAsync(string stamp, CancellationToken cancellationToken) =>
        ReadStateBestEffortAsync(
            "read when the records were last read again; reading them again", (DateTime?)null,
            () => ResumeStampAsync(stamp, cancellationToken), cancellationToken);

    private Task RecordLookBackAsync(IEnumerable<string> stamps, DateTime at, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record the look-back",
            () => SetResumeStampsAsync(stamps.ToDictionary(stamp => stamp, _ => (DateTime?)at), cancellationToken),
            cancellationToken);

    /// <summary>
    ///     Reads the treatments of a scheduled run: each type from its own resume point, then, once per
    ///     <see cref="TidepoolConstants.LookBackInterval"/>, over <see cref="TidepoolConstants.LookBack"/>.
    ///     A pump is often uploaded by hand, days after its doses, and a newer dose from a phone or another
    ///     device has by then moved the resume point past them.
    /// </summary>
    /// <remarks>
    ///     The look-back is a read of its own after the short one, so a look-back that fails holds back no
    ///     new dose. It then waits <see cref="TidepoolConstants.LookBackRetryInterval"/>. Each type keeps its
    ///     own stamps, so one that fails, or was off, says nothing about the other.
    /// </remarks>
    private async Task SyncScheduledTreatmentsAsync(
        TypeSync sync, SyncRequest request, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var starts = new Dictionary<SyncDataType, DateTime?>();
        var due = new List<SyncDataType>();
        var neverRead = false;
        foreach (var type in TreatmentTypes.Where(sync.ActiveTypes.Contains))
        {
            var lastRead = await LookBackStampAsync(TidepoolConstants.LookBackReadStamp(type), cancellationToken);
            starts[type] = TreatmentResumePoint(request, sync.Config, type, lastRead) is { } point
                ? TimeBounds.Earlier(point, now - TidepoolConstants.CorrectionWindow)
                : null;
            if (!await LookBackIsDueAsync(type, lastRead, now, cancellationToken))
                continue;
            due.Add(type);
            neverRead |= lastRead is null;
        }

        // A type that is off is read only to correlate the other, so it is read over the other's window.
        var bolusFrom = starts.TryGetValue(SyncDataType.Boluses, out var boluses) ? boluses : starts[SyncDataType.CarbIntake];
        var foodFrom = starts.TryGetValue(SyncDataType.CarbIntake, out var foods) ? foods : starts[SyncDataType.Boluses];

        // Before the first look-back of a type it may be owed a long stretch, whose meals are paired only
        // with doses read beside them.
        if (neverRead)
            bolusFrom = foodFrom = TimeBounds.Earlier(bolusFrom, foodFrom);

        if (due.Count > 0)
            await RecordLookBackAsync(due.Select(TidepoolConstants.LookBackAttemptStamp), now, cancellationToken);

        var landed = await SyncTreatmentsAsync(sync, bolusFrom, foodFrom, null, cancellationToken);
        if (due.Count == 0)
            return;

        DateTime? lookBackFrom = now - TidepoolConstants.LookBack;
        var shortFrom = TimeBounds.Later(bolusFrom, foodFrom);
        if (lookBackFrom < shortFrom)
            landed = landed.Intersect(
                await SyncTreatmentsAsync(sync, lookBackFrom, lookBackFrom, shortFrom, cancellationToken)).ToHashSet();

        await RecordLookBackAsync(due.Where(landed.Contains).Select(TidepoolConstants.LookBackReadStamp), now, cancellationToken);
    }

    private async Task<bool> LookBackIsDueAsync(
        SyncDataType type, DateTime? lastRead, DateTime now, CancellationToken cancellationToken) =>
        await LookBackIsDueAsync(
            TidepoolConstants.LookBackAttemptStamp(type), lastRead, TidepoolConstants.LookBackInterval, now, cancellationToken);

    private async Task<bool> LookBackIsDueAsync(
        string attemptStamp, DateTime? lastRead, TimeSpan interval, DateTime now, CancellationToken cancellationToken) =>
        FullWalkSchedule.IsDue(lastRead, interval, now)
        && FullWalkSchedule.IsDue(
            await LookBackStampAsync(attemptStamp, cancellationToken), TidepoolConstants.LookBackRetryInterval, now);

    /// <summary>
    ///     Where <paramref name="type"/> resumes. One with nothing stored has no point of its own, and would
    ///     be read from the first-sync start on every run. All of that was read by the time of its last
    ///     look-back, so it goes on from there.
    /// </summary>
    private DateTime? TreatmentResumePoint(
        SyncRequest request, TidepoolConnectorConfiguration config, SyncDataType type, DateTime? lastRead)
    {
        var point = request.Resume.Point(type);
        return lastRead is { } read && point <= FirstSyncStart(config) ? read - CatchUpOverlap : point;
    }

    /// <summary>Reads the treatments of a range in one window, without the gap <see cref="BaseConnectorService{TConfig}.GaplessWindowStart"/> describes.</summary>
    private async Task SyncTreatmentRangeAsync(
        TypeSync sync, SyncRequest request, CancellationToken cancellationToken)
    {
        var from = request.From;
        if (from is not null)
            foreach (var type in TreatmentTypes.Where(sync.ActiveTypes.Contains))
                from = ResumeFrom(from, TreatmentResumePoint(
                    request, sync.Config, type,
                    await LookBackStampAsync(TidepoolConstants.LookBackReadStamp(type), cancellationToken)));

        await SyncTreatmentsAsync(sync, from, from, request.To, cancellationToken);
    }

    /// <summary>
    ///     Reads the sensor glucose of the look-back, as <see cref="SyncScheduledTreatmentsAsync"/> reads the
    ///     treatments: a CGM that reports all the time moves the resume point past the readings of a pump or
    ///     receiver uploaded later. They are stored only where none are (<see cref="LateReadings"/>).
    /// </summary>
    private async Task SyncGlucoseLookBackAsync(
        TypeSync sync, SyncRequest request, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        var lastRead = await LookBackStampAsync(TidepoolConstants.SensorLookBackReadStamp, cancellationToken);
        if (!await LookBackIsDueAsync(
                TidepoolConstants.SensorLookBackAttemptStamp, lastRead, TidepoolConstants.SensorLookBackInterval, now, cancellationToken))
            return;

        await RecordLookBackAsync([TidepoolConstants.SensorLookBackAttemptStamp], now, cancellationToken);

        DateTime? from = now - TidepoolConstants.LookBack;
        var to = WindowStart(request, ResumeFamily.Glucose);
        if (from < to && !await SyncGlucoseAsync(sync, from, to, cancellationToken, onlyWhereMissing: true))
            return;

        await RecordLookBackAsync([TidepoolConstants.SensorLookBackReadStamp], now, cancellationToken);
    }

    /// <summary>Reads the sensor glucose of a range and publishes it.</summary>
    /// <returns>Whether it was read and saved.</returns>
    private async Task<bool> SyncGlucoseAsync(
        TypeSync sync, DateTime? from, DateTime? to, CancellationToken cancellationToken, bool onlyWhereMissing = false)
    {
        var (result, activeTypes, config, session) = sync;
        var (bgValues, refusal, failure) = await FetchDataAsync<TidepoolBgValue[]>(
            config, session, TidepoolConstants.DataTypes.Cbg, from, to, cancellationToken);
        if (bgValues is null)
        {
            RecordFetchFailure(result, SyncDataType.Glucose, activeTypes, refusal, failure);
            return false;
        }

        if (onlyWhereMissing)
            return await PublishOlderGlucoseSilentlyAsync(
                result, activeTypes, await MissingReadingsAsync(bgValues, cancellationToken), config, cancellationToken);

        var readings = _sensorGlucoseMapper.MapBgValues(bgValues).ToList();
        return await PublishRecordTypeAsync(result, activeTypes, readings, config, cancellationToken)
               || readings.Count == 0;
    }

    private async Task<List<SensorGlucose>> MissingReadingsAsync(
        TidepoolBgValue[] bgValues, CancellationToken cancellationToken)
    {
        var devices = bgValues.GroupBy(bg => bg?.DeviceId)
            .Select(device => _sensorGlucoseMapper.MapBgValues([.. device]).ToList())
            .Where(readings => readings.Count > 0)
            .ToList();
        if (devices.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return [.. devices.SelectMany(readings => readings)];

        var held = await publisher.Glucose.GetHeldSensorGlucoseTimesAsync(
            ConnectorSource,
            devices.Min(readings => readings[0].Timestamp) - TidepoolConstants.SameReadingWindow,
            devices.Max(readings => readings[^1].Timestamp) + TidepoolConstants.SameReadingWindow,
            cancellationToken);
        return LateReadings.WhereMissing(devices, held, TidepoolConstants.SameReadingWindow);
    }

    /// <summary>What every read of one run works with.</summary>
    private sealed record TypeSync(
        SyncResult Result, HashSet<SyncDataType> ActiveTypes, TidepoolConnectorConfiguration Config, TokenSession Session)
    {
        /// <inheritdoc cref="AccountSinceAsync"/>
        public DateTime? AccountSince { get; init; }
    }

    /// <summary>Reads the boluses and foods of one window each and publishes them.</summary>
    /// <returns>The types that were read and saved.</returns>
    private async Task<HashSet<SyncDataType>> SyncTreatmentsAsync(
        TypeSync sync, DateTime? bolusFrom, DateTime? foodFrom, DateTime? to, CancellationToken cancellationToken)
    {
        var (result, activeTypes, config, session) = sync;
        var bolusTask = FetchDataAsync<TidepoolBolus[]>(config, session, TidepoolConstants.DataTypes.Bolus, bolusFrom, to, cancellationToken);
        var foodTask = FetchDataAsync<TidepoolFood[]>(config, session, CarbTypes, foodFrom, to, cancellationToken);
        await Task.WhenAll(bolusTask, foodTask);

        var (boluses, bolusRefusal, bolusFailure) = await bolusTask;
        var (foods, foodRefusal, foodFailure) = await foodTask;

        var read = foods;
        if (foods is not null)
            (foods, foodRefusal, foodFailure) = await WithMealsAtTheEdgesAsync(sync, foods, foodFrom, to, cancellationToken);

        var treatments = _v4TreatmentMapper.MapTreatments(boluses, foods);
        var inExchanges = treatments.CarbsInExchanges;
        if (foods != read)
        {
            var ofRange = _v4TreatmentMapper.MapTreatments(null, read);
            treatments = OfMealsIn(treatments, ofRange);
            inExchanges = ofRange.CarbsInExchanges;
        }

        var answered = treatments;
        if (foods is not null && activeTypes.Contains(SyncDataType.CarbIntake))
            treatments = await WithStoredCarbsAsync(answered, foods, cancellationToken);
        var mappedBoluses = treatments.Boluses.Where(bolus => bolus.Insulin > 0).ToList();
        var mappedCarbs = treatments.CarbIntakes;
        if (activeTypes.Contains(SyncDataType.Boluses)
            && Unread.Take(UnreadRecordKind.Insulin, TidepoolV4TreatmentMapper.BolusRecords(boluses)) is > 0 and var unread)
            _logger.LogWarning(
                "[{ConnectorSource}] Left out {Count} boluses with no amount or time", ConnectorSource, unread);
        if (activeTypes.Contains(SyncDataType.CarbIntake))
        {
            mappedCarbs = await WithoutUnstoredZerosAsync(mappedCarbs, cancellationToken);
            result.CarbsInExchanges += inExchanges;
        }

        // Both fetches are issued whenever either type is active, because the correlation
        // that pairs a carb intake with a bolus needs the boluses even when boluses
        // themselves are not being synced.
        if (boluses is null)
            RecordFetchFailure(result, SyncDataType.Boluses, activeTypes, bolusRefusal, bolusFailure);
        if (foods is null)
            RecordFetchFailure(result, SyncDataType.CarbIntake, activeTypes, foodRefusal, foodFailure);

        // Boluses come from the bolus fetch and carb intakes from the food fetch, so each
        // type is reported only when its own fetch came back.
        var landed = new HashSet<SyncDataType>();
        if (boluses is not null
            && (await PublishRecordTypeAsync(result, activeTypes, mappedBoluses, config, cancellationToken)
                || mappedBoluses.Count == 0))
        {
            landed.Add(SyncDataType.Boluses);
            if (activeTypes.Contains(SyncDataType.Boluses))
                await DeleteBolusesOfNothingAsync(
                    [.. treatments.Boluses.Where(bolus => bolus is { Insulin: 0, SyncIdentifier: not null }).Select(bolus => bolus.LegacyId!)], cancellationToken);
        }

        if (foods is not null
            && (await PublishRecordTypeAsync(
                    result, activeTypes, mappedCarbs, config, cancellationToken, publish: MealPublishOf(treatments))
                || mappedCarbs.Count == 0))
            landed.Add(SyncDataType.CarbIntake);

        // After both publishes, so that a delete that fails holds back no dose and no meal.
        if (landed.Contains(SyncDataType.Boluses) && activeTypes.Contains(SyncDataType.Boluses))
            await DeleteRemovedBolusesAsync(
                AnswerOf(boluses!.Select(bolus => bolus?.Id), bolusFrom, to), sync.AccountSince, cancellationToken);
        if (landed.Contains(SyncDataType.CarbIntake) && activeTypes.Contains(SyncDataType.CarbIntake))
        {
            var deleted = await DeleteRemovedCarbIntakesAsync(
                AnswerOf(foods!.Select(food => food?.Id), foodFrom, to), sync.AccountSince, cancellationToken);

            // A deleted food can have held back the carbs of its wizard, which then are to be stored.
            if (deleted > 0 && treatments.MealEntries.Count > 0
                && !await PublishByRouteAsync(
                    mappedCarbs, config, cancellationToken,
                    publish: MealPublishOf(await WithStoredCarbsAsync(answered, foods!, cancellationToken))))
            {
                landed.Remove(SyncDataType.CarbIntake);
                RecordPublishOutcome(result, SyncDataType.CarbIntake, 0, success: false);
            }
        }

        return landed;

        static Func<IConnectorPublisher, IEnumerable<CarbIntake>, string, WriteOrigin, CancellationToken, Task<bool>>? MealPublishOf(
            TidepoolTreatments treatments) =>
            treatments.MealEntries.Count == 0
                ? null
                : (publisher, carbs, source, origin, token) =>
                    publisher.Treatments.PublishMealCarbsAsync(carbs, treatments.MealEntries, source, origin, token);
    }

    /// <summary>
    ///     What an answer over a range says of the stored records there, or null when one of them has no
    ///     id. Tidepool gives every record of the range, and none that was removed.
    /// </summary>
    private static SourceAnswer? AnswerOf(IEnumerable<string?> ids, DateTime? from, DateTime? to)
    {
        var named = ids.ToList();
        return named.Exists(string.IsNullOrEmpty)
            ? null
            : new SourceAnswer(
                from?.ToUniversalTime() ?? DateTime.UnixEpoch,
                to?.ToUniversalTime() ?? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
                named.Select(TidepoolV4TreatmentMapper.LegacyIdOf).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    ///     <paramref name="foods"/> with those beyond an end of the range that has a record beside it. A food and a wizard
    ///     on either side of an end are one meal, which neither read would show.
    /// </summary>
    /// <remarks>Reads three times the window, so that the foods of a wizard beyond the end come with the wizards beside them.</remarks>
    private async Task<(TidepoolFood[]? Foods, string? Refusal, FetchFailure? Failure)> WithMealsAtTheEdgesAsync(
        TypeSync sync, TidepoolFood[] foods, DateTime? from, DateTime? to, CancellationToken cancellationToken)
    {
        var window = TidepoolV4TreatmentMapper.SameMealWindow;
        foreach (var edge in new[] { from, to }.OfType<DateTime>().Select(edge => edge.ToUniversalTime()))
        {
            if (!foods.Any(food => food?.Time is { } time && (time.ToUniversalTime() - edge).Duration() <= window))
                continue;

            var (beyond, refusal, failure) = await FetchDataAsync<TidepoolFood[]>(
                sync.Config, sync.Session, CarbTypes, edge - 3 * window, edge + 3 * window, cancellationToken);
            if (beyond is null)
                return (null, refusal, failure);
            var ids = foods.Select(food => food?.Id).ToHashSet();
            foods = [.. foods, .. beyond.Where(food => !ids.Contains(food?.Id))];
        }

        return (foods, null, null);
    }

    private const string CarbTypes = $"{TidepoolConstants.DataTypes.Food},{TidepoolConstants.DataTypes.Wizard}";

    /// <summary>The carbs of <paramref name="read"/>, and the others that are one meal with one of them.</summary>
    private static TidepoolTreatments OfMealsIn(TidepoolTreatments treatments, TidepoolTreatments read)
    {
        var inside = read.CarbIntakes.Select(carbs => carbs.LegacyId!).ToHashSet(StringComparer.Ordinal);
        var meals = treatments.MealEntries.GroupBy(entry => entry.Boluses[0].LegacyId)
            .Where(meal => meal.SelectMany(RecordsOf).Any(inside.Contains))
            .ToList();
        inside.UnionWith(meals.SelectMany(meal => meal.SelectMany(RecordsOf)));
        return treatments with
        {
            CarbIntakes = [.. treatments.CarbIntakes.Where(carbs => inside.Contains(carbs.LegacyId!))],
            Wizards = Inside(treatments.Wizards),
            Foods = Inside(treatments.Foods),
            MealEntries = [.. meals.SelectMany(meal => meal)],
        };

        List<List<CarbIntake>> Inside(IReadOnlyList<IReadOnlyList<CarbIntake>> entries) =>
        [
            .. entries.Select(copies => copies.Where(copy => inside.Contains(copy.LegacyId!)).ToList())
                .Where(copies => copies.Count > 0),
        ];

        static IEnumerable<string> RecordsOf(MealEntry entry) =>
            entry.Boluses.Select(wizard => wizard.LegacyId).Append(entry.LegacyId);
    }

    /// <summary>
    ///     <paramref name="treatments"/> with each stored record beside a wizard that the answer lacks. A food that was
    ///     removed from Tidepool can stay stored (<see cref="SourceAnswer"/>), and the carbs of its wizard were held back for it.
    ///     Carbs that a person deleted count too: Tidepool can give their meal again under another id.
    /// </summary>
    private async Task<TidepoolTreatments> WithStoredCarbsAsync(
        TidepoolTreatments treatments, TidepoolFood[] foods, CancellationToken cancellationToken)
    {
        var carbs = treatments.Wizards.Concat(treatments.Foods).SelectMany(copies => copies).ToList();
        if (carbs.Count == 0 || Publisher is not { IsAvailable: true } publisher)
            return treatments;

        var window = TidepoolV4TreatmentMapper.SameMealWindow + DuplicateMatchingWindow.Width;
        var answered = foods.Select(food => TidepoolV4TreatmentMapper.LegacyIdOf(food?.Id))
            .Concat(treatments.Boluses.Select(bolus => bolus.LegacyId!)).ToHashSet(StringComparer.Ordinal);
        // A record that is given with no carbs now was corrected, and is no meal.
        var withoutCarbs = answered.Except(carbs.Select(record => record.LegacyId!)).ToHashSet(StringComparer.Ordinal);
        var deleted = (await publisher.Treatments.GetDeletedCarbIntakesAsync(
                ConnectorSource, carbs.Min(record => record.Timestamp) - window, carbs.Max(record => record.Timestamp) + window,
                TidepoolV4TreatmentMapper.SameMealWindow, cancellationToken))
            .Where(row => !withoutCarbs.Contains(row.Carbs.LegacyId!)).ToList();
        if (deleted.Count > 0)
            treatments = TidepoolV4TreatmentMapper.WithDeleted(treatments, deleted);

        var wizards = treatments.Wizards.SelectMany(copies => copies).ToList();
        if (wizards.Count == 0)
            return treatments;

        var ids = (await publisher.Treatments.GetStoredTreatmentIdsAsync(
                ConnectorSource, wizards.Min(wizard => wizard.Timestamp) - window, wizards.Max(wizard => wizard.Timestamp) + window,
                cancellationToken))
            .Where(row => !answered.Contains(row.Key) && wizards.Any(wizard => (wizard.Timestamp - row.Value).Duration() <= window))
            .Select(row => row.Key).ToList();
        if (ids.Count == 0)
            return treatments;

        var entries = (await publisher.Treatments.GetStoredCarbIntakesAsync(ids, cancellationToken)).Values
            .Select(stored => TidepoolV4TreatmentMapper.EntryOfStored(stored, treatments)).OfType<MealEntry>();
        return treatments with { MealEntries = [.. treatments.MealEntries, .. entries] };
    }

    /// <summary>
    ///     <paramref name="carbs"/> without the records of 0 g that are not stored. One that is stored was corrected to 0.
    /// </summary>
    private async Task<List<CarbIntake>> WithoutUnstoredZerosAsync(List<CarbIntake> carbs, CancellationToken cancellationToken)
    {
        var zeros = carbs.Where(record => record.Carbs == 0).Select(record => record.LegacyId!).ToList();
        if (zeros.Count == 0)
            return carbs;

        var stored = Publisher is { IsAvailable: true } publisher
            ? await publisher.Treatments.GetStoredCarbIntakesAsync(zeros, cancellationToken)
            : new Dictionary<string, CarbIntake>();
        return [.. carbs.Where(record => record.Carbs != 0 || stored.ContainsKey(record.LegacyId!))];
    }

    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        TidepoolConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };

        var activeTypes = ResolveActiveTypes(request, config);
        if (activeTypes.Count == 0)
            return result;

        var sync = new TypeSync(result, activeTypes, config, session);
        var glucoseLanded = false;

        if (activeTypes.Contains(SyncDataType.Glucose))
        {
            try
            {
                glucoseLanded = await SyncGlucoseAsync(
                    sync, GaplessWindowStart(request, ResumeFamily.Glucose), request.To, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.Glucose, ex);
            }
        }

        if (activeTypes.Contains(SyncDataType.ManualBG))
        {
            try
            {
                await SyncFingerSticksAsync(sync, request, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, SyncDataType.ManualBG, ex);
            }
        }

        if (activeTypes.Overlaps(TreatmentTypes))
        {
            try
            {
                sync = sync with
                {
                    AccountSince = await AccountSinceAsync(
                        (await TokenProvider.GetCachedSessionAsync())?.Metadata?.GetValueOrDefault("UserId"), cancellationToken),
                };
                await (request.Resume.Scheduled
                    ? SyncScheduledTreatmentsAsync(sync, request, cancellationToken)
                    : SyncTreatmentRangeAsync(sync, request, cancellationToken));
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.Treatments, ex);
            }
        }

        // After the treatments, so a look-back that is slow or fails holds back no new dose.
        if (request.Resume.Scheduled && (request.DataTypes.Count == 0 || request.DataTypes.Contains(SyncDataType.ManualBG)))
        {
            try
            {
                await SyncFingerStickLookBackAsync(sync, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, SyncDataType.ManualBG, ex);
            }
        }

        if (glucoseLanded && request.Resume.Scheduled)
        {
            try
            {
                await SyncGlucoseLookBackAsync(sync, request, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                RecordTypeSyncError(result, ConnectorRead.Glucose, ex);
            }
        }

        return result;
    }

    /// <summary>
    ///     Fetches typed data from the Tidepool API data endpoint.
    /// </summary>
    /// <returns>
    ///     The deserialized collection, or <c>null</c> when the fetch failed: no user id, an error
    ///     response, or exhausted retries. A caller must not read that as an empty window: a type
    ///     the sync could not check has to go unreported, because the count the tenant's sync card
    ///     renders as "checked, found nothing" is a claim the source was reached. With a null
    ///     collection, the refusal is what to tell the tenant when Tidepool refused a new session too, and
    ///     the failure is why, read as soon as the fetch ends because two run at once and the base keeps only the
    ///     last.
    /// </returns>
    private async Task<(T? Data, string? Refusal, FetchFailure? Failure)> FetchDataAsync<T>(
        TidepoolConnectorConfiguration config, TokenSession session,
        string dataType, DateTime? startDate, DateTime? endDate, CancellationToken cancellationToken) where T : class
    {
        var cached = await TokenProvider.GetCachedSessionAsync();
        var userId = cached?.Metadata?.GetValueOrDefault("UserId");
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning(
                "[{ConnectorSource}] Cannot fetch data: missing user ID",
                ConnectorSource);
            return (null, null, ConnectorSyncReason.SignInUnavailable);
        }

        try
        {
            var data = await ExecuteWithRetryAsync(
                async () => await FetchDataCoreAsync<T>(config, session.Token, userId, dataType, startDate, endDate, cancellationToken),
                async () =>
                {
                    if (!await session.ReauthenticateAsync()) return false;
                    var refreshedSession = await TokenProvider.GetCachedSessionAsync();
                    userId = refreshedSession?.Metadata?.GetValueOrDefault("UserId");
                    return !string.IsNullOrEmpty(userId);
                },
                maxRetries: config.MaxRetryAttempts,
                operationName: $"FetchTidepoolData({dataType})",
                cancellationToken: cancellationToken
            );
            return (data, null, data is null ? RequestFailure : null);
        }
        catch (SourceRefusedAccessException ex)
        {
            return (null, ex.Message, FetchFailure.Of(ex));
        }
    }

    private async Task<T?> FetchDataCoreAsync<T>(
        TidepoolConnectorConfiguration config,
        string token, string userId, string dataType, DateTime? startDate, DateTime? endDate,
        CancellationToken cancellationToken) where T : class
    {
        var url = $"/data/{userId}?type={dataType}";

        if (startDate.HasValue)
            url += $"&startDate={startDate.Value.ToUniversalTime():o}";
        if (endDate.HasValue)
            url += $"&endDate={endDate.Value.ToUniversalTime():o}";

        url = _serverResolver.BuildUrl(config, url);

        var headers = new Dictionary<string, string>
        {
            [TidepoolConstants.Headers.SessionToken] = token
        };

        var response = await GetWithHeadersAsync(url, headers, cancellationToken);

        await response.EnsureSuccessWithBodyAsync(cancellationToken);

        return await DeserializeResponseAsync<T>(response, cancellationToken);
    }
}
