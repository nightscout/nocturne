using System.Globalization;
using System.Threading.Channels;
using Nocturne.API.Multitenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Services.Demo.Configuration;
using Nocturne.Services.Demo.Services;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.Entries;

namespace Nocturne.API.Services.Seeding;

/// <summary>Persisted record counts from one <see cref="SampleDataSeeder.SeedAsync"/> run.</summary>
public sealed record SampleDataSeedResult(
    int Entries,
    int Treatments,
    int SleepSessions,
    int HeartRates,
    int StepCounts,
    int DeviceChanges,
    int TrackerDefinitions,
    int TrackerInstances,
    int AlertRules,
    int AlertExcursions,
    int DeviceStatuses,
    int Profiles,
    int Foods,
    int StateSpans,
    int Notifications)
{
    /// <summary>What a seed that found its tenant already seeded writes.</summary>
    public static SampleDataSeedResult None { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}

/// <summary>
/// Populates a tenant with realistic sample data covering every data type the
/// platform can hold, driven by the demo service's unified oref simulation
/// timeline: CGM entries, fingersticks and calibrations, treatments (boluses,
/// carbs, temp basals, BG checks, notes), Trio-style device status (APS
/// snapshots with predictions, pump reservoir/battery, phone battery), the
/// therapy profile, device-change events, sleep, heart rate, steps, consumable
/// trackers, alert rules with alarm history and their in-app notifications,
/// state spans (pump mode, overrides, exercise, illness, travel), the food
/// library with per-meal attribution, patient record and devices, body weight,
/// the timezone timeline, a clock face, and a DND-window example. Everything
/// writes through the decomposers and repositories production writes go through,
/// so device attribution, the v4 canonical streams, and RLS tenant context are
/// handled exactly like production writes; the glucose history goes through
/// <see cref="ISampleDataHistoryWriter"/>.
///
/// Two callers: the dev-only admin endpoints (Development, dataSource
/// "dev-sample") and <see cref="Demo.DemoSampleSeedJob"/>, which the demo admin
/// endpoint requests after each regenerate (dataSource "demo-service").
/// </summary>
internal sealed class SampleDataSeeder
{
    private const string AuditEndpoint = "service:sample-data-seeder";

    private readonly ITenantAccessor _tenantAccessor;
    private readonly INocturneDbContextFactory _contexts;
    private readonly ISubjectRepository _subjects;
    private readonly IEntryService _entryService;
    private readonly ITreatmentService _treatmentService;
    private readonly ISleepService _sleepService;
    private readonly ITrackerRepository _trackerRepository;
    private readonly IAlertRuleRepository _alertRules;
    private readonly IAlertReferenceService _alertReferences;
    private readonly AlertRuleRetirement _alertRetirement;
    private readonly IRuleScopeClassifier _scopeClassifier;
    private readonly IProfileWriteService _profileWriteService;
    private readonly ISampleDataHistoryWriter _history;
    private readonly ICompressionLowDetectionService _compressionLowDetectionService;
    private readonly ICompressionLowService _compressionLowService;
    private readonly ICompressionLowRepository _compressionLowRepository;
    private readonly ITreatmentFoodRepository _treatmentFoods;
    private readonly IStateSpanRepository _stateSpans;
    private readonly IProfileActivationRepository _profileActivations;
    private readonly ITempBasalRepository _tempBasals;
    private readonly IInAppNotificationRepository _notifications;
    private readonly IDemoDataPurge _demoPurge;
    private readonly IRecordChangePublisher? _changes;
    private readonly TimeProvider _time;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<SampleDataSeeder> _logger;

    internal const int MaxDays = 365;

    /// <summary>The newest history, written before the rest so a seeded tenant reads as current at once.</summary>
    internal static readonly TimeSpan NewestFirst = TimeSpan.FromDays(1);

    /// <summary>A fixed seed, so seeding the same range again writes the same history.</summary>
    private const int RandomSeed = 1;

    /// <summary>Most recent alarm episodes to materialize as excursions/instances.</summary>
    private const int MaxAlarmEpisodes = 40;

    /// <summary>Most recent alarm episodes to mirror as in-app notifications.</summary>
    internal const int MaxAlarmNotifications = 6;

    /// <summary>The names the demo gave its rules before they carried a starter kind, which a re-seed finds them by.</summary>
    private static readonly IReadOnlyDictionary<StarterAlertKind, IReadOnlyList<string>> PreStarterNames =
        new Dictionary<StarterAlertKind, IReadOnlyList<string>>
        {
            [StarterAlertKind.UrgentLow] = ["Urgent Low"],
            [StarterAlertKind.Low] = ["Low"],
            [StarterAlertKind.High] = ["High"],
            [StarterAlertKind.NoReadings] = ["Signal Loss"],
        };

    private const string SeededNotificationSource = "sample-seed";

    /// <summary>
    /// Default source for dev seeding. The generator stamps records with
    /// DataSources.DemoService, which DataSources.IsEphemeral hides from every
    /// non-demo tenant's reads — seeded data must carry a non-ephemeral source
    /// to be visible. The demo tenant passes DataSources.DemoService instead.
    /// </summary>
    public const string DevSampleDataSource = "dev-sample";

    public SampleDataSeeder(
        ITenantAccessor tenantAccessor,
        INocturneDbContextFactory contexts,
        ISubjectRepository subjects,
        IEntryService entryService,
        ITreatmentService treatmentService,
        ISleepService sleepService,
        ITrackerRepository trackerRepository,
        IAlertRuleRepository alertRules,
        IAlertReferenceService alertReferences,
        AlertRuleRetirement alertRetirement,
        IRuleScopeClassifier scopeClassifier,
        IProfileWriteService profileWriteService,
        ISampleDataHistoryWriter history,
        ICompressionLowDetectionService compressionLowDetectionService,
        ICompressionLowService compressionLowService,
        ICompressionLowRepository compressionLowRepository,
        ITreatmentFoodRepository treatmentFoods,
        IStateSpanRepository stateSpans,
        IProfileActivationRepository profileActivations,
        ITempBasalRepository tempBasals,
        IInAppNotificationRepository notifications,
        IDemoDataPurge demoPurge,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        ILogger<SampleDataSeeder> logger,
        IRecordChangePublisher? changes = null)
    {
        _tenantAccessor = tenantAccessor;
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _subjects = subjects ?? throw new ArgumentNullException(nameof(subjects));
        _entryService = entryService;
        _treatmentService = treatmentService;
        _sleepService = sleepService;
        _trackerRepository = trackerRepository;
        _alertRules = alertRules;
        _alertReferences = alertReferences;
        _alertRetirement = alertRetirement;
        _scopeClassifier = scopeClassifier;
        _profileWriteService = profileWriteService;
        _history = history;
        _compressionLowDetectionService = compressionLowDetectionService;
        _compressionLowService = compressionLowService;
        _compressionLowRepository = compressionLowRepository;
        _treatmentFoods = treatmentFoods;
        _stateSpans = stateSpans;
        _profileActivations = profileActivations;
        _tempBasals = tempBasals;
        _notifications = notifications;
        _demoPurge = demoPurge;
        _changes = changes;
        _time = time;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    /// <summary>
    /// Runs <see cref="SeedAsync"/> in a DI scope of <paramref name="tenant"/>'s own, so the calling
    /// request's tenant is left as it was. Dev-only and demo-admin routes bypass tenant resolution,
    /// so the caller's scope has no tenant of its own to seed under.
    /// </summary>
    public static async Task<SampleDataSeedResult> SeedInTenantScopeAsync(
        IServiceProvider services,
        TenantContext tenant,
        int days,
        Guid? ownerSubjectId,
        string dataSource = DevSampleDataSource,
        bool includeGlucose = true,
        DemoArchetype? archetype = null,
        CancellationToken ct = default)
    {
        await using var scope = TenantJobScope.Open(services, tenant, AuditEndpoint);
        return await scope.ServiceProvider.GetRequiredService<SampleDataSeeder>()
            .SeedAsync(tenant, days, ownerSubjectId, dataSource, includeGlucose, archetype, ct);
    }

    /// <summary>
    /// Generates and persists <paramref name="days"/> days of sample data.
    /// <paramref name="ownerSubjectId"/> owns the seeded tracker definitions,
    /// clock faces, food favorites, and notifications; when null, those
    /// per-user types are skipped. With <paramref name="includeGlucose"/>
    /// false, entries/treatments/device status are assumed already present and
    /// alarm history derives from the stored glucose instead of the generated
    /// stream. Re-seeding is idempotent for every type except
    /// treatments, which append; a reading or device status whose legacy id is stored is skipped, not
    /// updated, so a range seeded again keeps the values first written. With an <paramref name="archetype"/>, the tenant is that demo person:
    /// the data is shaped by its row, and a tenant that already holds a sample timeline is left as
    /// it is, since the live feed has carried that timeline on. One that holds none has the demo
    /// service's records removed first, since a seed that stopped part-way left them without one.
    /// </summary>
    public async Task<SampleDataSeedResult> SeedAsync(
        TenantContext tenant,
        int days,
        Guid? ownerSubjectId,
        string dataSource = DevSampleDataSource,
        bool includeGlucose = true,
        DemoArchetype? archetype = null,
        CancellationToken ct = default)
    {
        var gate = SampleDataTimeline.GateFor(tenant.TenantId);
        await gate.WaitAsync(ct);
        try
        {
            return await SeedUngatedAsync(tenant, days, ownerSubjectId, dataSource, includeGlucose, archetype, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SampleDataSeedResult> SeedUngatedAsync(
        TenantContext tenant,
        int days,
        Guid? ownerSubjectId,
        string dataSource,
        bool includeGlucose,
        DemoArchetype? archetype,
        CancellationToken ct)
    {
        await using var db = await _contexts.CreateAsync(ct);
        days = Math.Clamp(days, 1, MaxDays);

        if (_tenantAccessor.TenantId != tenant.TenantId)
            throw new InvalidOperationException(
                $"Seed {tenant.Slug} from a scope of its own; see {nameof(SeedInTenantScopeAsync)}.");

        if (archetype is not null)
        {
            if (await SampleDataTimeline.ReadAsync(db, ct) is not null)
                return SampleDataSeedResult.None;

            if (includeGlucose && await _demoPurge.HoldsDataAsync(ct))
                await _demoPurge.PurgeAsync(ct);
        }

        var config = ConfigurationFor(days, archetype);
        var clock = SeedingClock.Resolve(
            await db.PatientRecords.AsNoTracking().Select(r => r.Timezone).FirstOrDefaultAsync(ct), _time);
        // One end for every generated stream, so the loop and the pump mode spans agree on the quiet
        // end (DemoLoopInterruptions.QuietBeforeEnd).
        var seedEnd = clock.UtcNow;

        // The episode tracker rides along with the glucose stream so alarm
        // history matches the lows/highs actually visible on the chart.
        var episodeTracker = new DemoAlertSeeds.GlucoseEpisodeTracker(DemoAlertSeeds.Defaults);

        await SeedPatientProfileAsync(db, clock, archetype, ct);

        // Seed the therapy profile before glucose so scheduled-basal context
        // exists from the first record.
        var profilesCreated = await SeedProfileAsync(db, config, clock, ct);

        var entryCount = 0;
        var treatmentCount = 0;
        var deviceStatusCount = 0;
        var mealCarbLinks = new List<(DateTime Time, string MealName)>();

        // The simulation only runs forward, so the newest day is written from a first run over the whole window and
        // the rest from a second, which repeats it step for step.
        var newestFrom = seedEnd - NewestFirst;
        if (includeGlucose)
        {
            var newest = new SampleDataChunk();
            foreach (var step in Generator(config, clock).GenerateHistoricalTimeline(seedEnd))
            {
                ct.ThrowIfCancellationRequested();

                var readings = ReadingsOf(step, config);
                if (readings.Count > 0)
                    episodeTracker.Observe(step.Entry.Mills.ToUtcDateTime(), step.Entry.Sgv);
                foreach (var treatment in step.Treatments)
                {
                    if (treatment.EventType == TreatmentTypes.Carbs && treatment.FoodType is { Length: > 0 })
                        mealCarbLinks.Add((treatment.Mills.ToUtcDateTime(), treatment.FoodType));
                }

                entryCount += readings.Count + ExtraEntriesOf(step, config).Count;
                treatmentCount += step.Treatments.Count + DemoCoverageSeeds.FingerstickTreatments(readings).Count();
                deviceStatusCount += DemoDeviceStatusGenerator.Cycles(step) ? 1 : 0;
                if (step.Utc >= newestFrom)
                    newest.Add(RecordsOf(step, readings, clock, config, dataSource));
            }

            await _history.WriteAsync(newest, dataSource, ct);
        }
        else
        {
            // Replay the stored stream so seeded alarm history matches the
            // chart exactly.
            var since = clock.UtcNow.AddDays(-days);
            var stored = db.SensorGlucose
                .AsNoTracking()
                .Where(e => e.Timestamp >= since && e.DataSource == dataSource)
                .OrderBy(e => e.Timestamp)
                .Select(e => new { e.Timestamp, e.Mgdl })
                .AsAsyncEnumerable();
            await foreach (var reading in stored.WithCancellation(ct))
                episodeTracker.Observe(reading.Timestamp, reading.Mgdl);
        }
        episodeTracker.Flush();

        // What the dashboard reads as current (device ages, trackers, pump mode, alarms, the food library) depends
        // on the schedule and the first run, not on the stored history, so it comes before the older days.

        // Device changes as treatments: the decomposer turns them into
        // DeviceEvents, which drive the dashboard age pills (SAGE/CAGE/…).
        // The schedule is deterministic, so filter out changes whose
        // DeviceEvent already exists — a re-seed would otherwise insert exact
        // duplicates (treatments have no sync key).
        var deviceSchedule = DemoDeviceLifecycle.GenerateSchedule(clock.LocalNow, days, clock.Demo, archetype);
        var existingDeviceEventTimes = (await db.DeviceEvents
                .AsNoTracking()
                .Where(d => d.DataSource == dataSource)
                .Select(d => d.Timestamp)
                .ToListAsync(ct))
            .ToHashSet();
        var deviceTreatments = deviceSchedule
            .Where(e => !existingDeviceEventTimes.Contains(e.TimestampUtc))
            .Select(e => DemoDeviceLifecycle.ToTreatment(e, dataSource))
            .ToList();
        if (deviceTreatments.Count > 0)
            await _treatmentService.CreateTreatmentsAsync(deviceTreatments, WriteOrigin.Backfill, ct);

        var (trackerDefinitions, trackerInstances) =
            await SeedTrackersAsync(db, deviceSchedule, ownerSubjectId, archetype, ct);
        var (alertRules, alertExcursions) =
            await SeedAlertsAsync(db, tenant.TenantId, ownerSubjectId, episodeTracker.Episodes, ct);
        var stateSpanCount = await SeedStateSpansAsync(clock, days, dataSource, archetype, ct);
        var (foods, foodCount) = await SeedFoodLibraryAsync(db, ownerSubjectId, ct);
        await LinkMealFoodsAsync(db, clock, [.. mealCarbLinks.Where(m => m.Time >= newestFrom)], foods, ct);

        if (includeGlucose)
        {
            await WriteOlderAsync(config, clock, seedEnd, newestFrom, dataSource, ct);
            await _history.CompleteAsync(ct);

            await StampTempBasalScheduledRatesAsync(clock, dataSource, config.BasalRate, ct);

            // Every meal, since linking replaces a meal's lines: one whose intake was not stored yet is linked now.
            await LinkMealFoodsAsync(db, clock, mealCarbLinks, foods, ct);
        }

        var sleepCount = await SeedSleepAsync(clock, days, dataSource, archetype, ct);
        var (heartRateCount, stepCount) = await SeedActivityAsync(clock, days, dataSource, archetype, ct);
        if (includeGlucose && dataSource == Nocturne.Core.Constants.DataSources.DemoService && archetype is null)
            await SeedCompressionLowReviewsAsync(clock, days, ct);

        await SeedBodyWeightAsync(db, clock, days, dataSource, ct);
        await SeedTimezoneTimelineAsync(db, clock, days, ct);
        if (await SeedDndWindowAsync(db, clock, ct))
            await _changes.PublishWrittenAsync([typeof(DndWindowRecord)]);
        var clockFaces = await SeedClockFacesAsync(db, ownerSubjectId, ct);
        var notificationCount = await SeedNotificationsAsync(ownerSubjectId, episodeTracker.Episodes, ct);
        await SeedLabHbA1cAsync(db, clock, dataSource, ct);

        // Last, so the live feed never continues a seed still being written. The demo host's own
        // service streams its realtime data.
        if (includeGlucose && (archetype is not null || dataSource != Nocturne.Core.Constants.DataSources.DemoService))
        {
            var firstDay = clock.Demo.ToLocal(seedEnd).AddDays(-config.BackfillDays).Date;
            await SampleDataTimeline.WriteAsync(
                db,
                new SampleDataTimeline(firstDay, seedEnd, seedEnd, clock.ZoneId, dataSource, archetype?.Key),
                ct);
        }

        _logger.LogInformation(
            "Seeded tenant {Slug} ({Days} days): {Entries} entries, {Treatments} treatments, "
            + "{DeviceStatuses} device statuses, {Profiles} profiles, {DeviceChanges} device changes, "
            + "{Sleep} sleep sessions, {HeartRates} heart rates, {Steps} step buckets, "
            + "{TrackerDefs} tracker definitions, {TrackerInstances} tracker instances, "
            + "{AlertRules} alert rules, {Excursions} alarm excursions, {Foods} foods, "
            + "{StateSpans} state spans, {ClockFaces} clock faces, {Notifications} notifications",
            tenant.Slug, days, entryCount, treatmentCount, deviceStatusCount, profilesCreated,
            deviceTreatments.Count, sleepCount, heartRateCount, stepCount, trackerDefinitions,
            trackerInstances, alertRules, alertExcursions, foodCount, stateSpanCount, clockFaces,
            notificationCount);

        return new SampleDataSeedResult(
            entryCount, treatmentCount, sleepCount, heartRateCount, stepCount,
            deviceTreatments.Count, trackerDefinitions, trackerInstances,
            alertRules, alertExcursions, deviceStatusCount, profilesCreated,
            foodCount, stateSpanCount, notificationCount);
    }

    /// <summary>
    /// Writes the history before <paramref name="newestFrom"/> from a second run of the simulation, generated on a
    /// producer that keeps at most two chunks ahead of the writes, so generating a chunk overlaps writing the last.
    /// </summary>
    private async Task WriteOlderAsync(
        DemoModeConfiguration config, SeedingClock clock, DateTime seedEnd, DateTime newestFrom, string dataSource,
        CancellationToken ct)
    {
        var chunks = Channel.CreateBounded<SampleDataChunk>(2);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var producer = Task.Run(
            async () =>
            {
                var older = new SampleDataChunk();
                foreach (var step in Generator(config, clock).GenerateHistoricalTimeline(seedEnd).TakeWhile(s => s.Utc < newestFrom))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    older.Add(RecordsOf(step, clock, config, dataSource));
                    if (older.Entries.Count >= SampleDataHistoryWriter.ChunkSize)
                    {
                        await chunks.Writer.WriteAsync(older, stop.Token);
                        older = new SampleDataChunk();
                    }
                }

                if (!older.IsEmpty)
                    await chunks.Writer.WriteAsync(older, stop.Token);
            },
            stop.Token);
        _ = producer.ContinueWith(
            done => chunks.Writer.TryComplete(done.Exception?.GetBaseException()), TaskScheduler.Default);

        try
        {
            await foreach (var chunk in chunks.Reader.ReadAllAsync(ct))
            {
                // A chunk already buffered is read without a look at the token.
                ct.ThrowIfCancellationRequested();
                await _history.WriteAsync(chunk, dataSource, ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
        }

        await producer;
    }

    /// <summary>What one timeline step stores, stamped with <paramref name="dataSource"/>.</summary>
    internal static StepRecords RecordsOf(
        DemoTimeStep step, SeedingClock clock, DemoModeConfiguration config, string dataSource) =>
        RecordsOf(step, ReadingsOf(step, config), clock, config, dataSource);

    /// <summary>The glucose readings <paramref name="step"/> stores.</summary>
    private static IReadOnlyList<Entry> ReadingsOf(DemoTimeStep step, DemoModeConfiguration config) =>
        config.Archetype is null
            ? DemoCoverageSeeds.CgmReadings(step)
            : DemoCoverageSeeds.PrimaryReadings(step);

    /// <summary>The finger sticks and calibrations <paramref name="step"/> stores.</summary>
    private static IReadOnlyList<Entry> ExtraEntriesOf(DemoTimeStep step, DemoModeConfiguration config) =>
        config.Archetype is null ? DemoCoverageSeeds.ExtraEntries(step) : step.ExtraEntries;

    private static StepRecords RecordsOf(
        DemoTimeStep step, IReadOnlyList<Entry> readings, SeedingClock clock, DemoModeConfiguration config,
        string dataSource)
    {
        List<Entry> entries = [.. readings, .. ExtraEntriesOf(step, config)];
        foreach (var entry in entries)
        {
            entry.DataSource = dataSource;
            // Deterministic legacy id, so writing a step again skips the readings it already wrote.
            entry.Id = $"{entry.Mills:x16}{EntryKindCode(entry.Type):x8}";
        }
        List<Treatment> treatments = [.. step.Treatments, .. DemoCoverageSeeds.FingerstickTreatments(readings)];
        foreach (var treatment in treatments)
            treatment.DataSource = dataSource;

        var status = DemoDeviceStatusGenerator.ForStep(
            step, clock.Demo, config.TargetGlucose, config.BasalRate, config.Archetype);
        // Deterministic legacy id, so a re-seed skips the statuses it already wrote.
        status?.Id = status.Mills.ToString("x24");

        return new StepRecords(entries, treatments, status);
    }

    private static int EntryKindCode(string? type) => type switch
    {
        "sgv" => 1,
        "mbg" => 2,
        "cal" => 3,
        _ => 4,
    };

    private DemoDataGenerator Generator(DemoModeConfiguration config, SeedingClock clock) => new(
        Options.Create(config),
        clock.Demo,
        _loggerFactory.CreateLogger<DemoDataGenerator>(),
        _loggerFactory);

    internal sealed record StepRecords(
        IReadOnlyList<Entry> Entries,
        IReadOnlyList<Treatment> Treatments,
        DeviceStatus? Status);

    /// <summary>The simulation every seed of <paramref name="days"/> days of <paramref name="archetype"/> runs.</summary>
    internal static DemoModeConfiguration ConfigurationFor(int days, DemoArchetype? archetype = null) =>
        archetype?.ConfigurationFor(days) ?? new() { BackfillDays = days, RandomSeed = RandomSeed };

    /// <summary>
    /// Seeds the Nightscout profile document through the profile write service
    /// (which decomposes it into TherapySettings plus the basal/carb-ratio/
    /// sensitivity/target schedules), unless the demo profile already exists.
    /// </summary>
    private async Task<int> SeedProfileAsync(
        NocturneDbContext db, DemoModeConfiguration config, SeedingClock clock, CancellationToken ct)
    {
        var exists = await db.TherapySettings
            .AnyAsync(t => t.ProfileName == DemoTherapyProfile.ProfileName, ct);
        if (exists)
            return 0;

        await _profileWriteService.CreateProfilesAsync(
            [DemoTherapyProfile.BuildProfile(config, clock.UtcNow, clock.ZoneId)], ct);
        return 1;
    }

    /// <summary>
    /// One overnight sleep session per night, generated by the shared
    /// scenario-aware generator and written through <see cref="ISleepService"/>
    /// so RLS, entity mapping, and (Source, OriginalId) dedup on re-seed are
    /// handled like a connector import. Anchored to the tenant's local midnight
    /// so bedtime lands at night in the tenant's zone; stored as UTC.
    /// </summary>
    private async Task<int> SeedSleepAsync(
        SeedingClock clock, int days, string sourceApp, DemoArchetype? archetype, CancellationToken ct)
    {
        var count = 0;
        for (var d = 1; d <= days; d++)
        {
            // Night ending on the morning of (today - d + 1).
            var localMorning = clock.LocalToday.AddDays(-(d - 1));
            var session = DemoHealthDataGenerator.GenerateSleepSession(localMorning, sourceApp, clock.Demo, archetype);

            // Seeding before ~08:00 local would otherwise write last night's
            // session with an EndTime still in the future.
            if (session.EndTime > clock.UtcNow)
                continue;

            await _sleepService.UpsertSessionAsync(session, ct);
            count++;
        }

        return count;
    }

    /// <summary>
    /// Heart rate (5-minute cadence) and hourly step buckets per day, clamped
    /// to the present so today's partial day carries no future samples.
    /// Deterministic sync identifiers make re-seeding update in place.
    /// </summary>
    private async Task<(int HeartRates, int Steps)> SeedActivityAsync(
        SeedingClock clock, int days, string dataSource, DemoArchetype? archetype, CancellationToken ct)
    {
        var heartRates = new List<HeartRate>();
        var stepCounts = new List<StepCount>();

        for (var d = 0; d < days; d++)
        {
            var (dayHeartRates, daySteps) = DemoHealthDataGenerator.GenerateDailyActivity(
                clock.LocalToday.AddDays(-d), dataSource, clock.Demo, archetype);
            heartRates.AddRange(dayHeartRates.Where(h => h.Timestamp <= clock.UtcNow));
            stepCounts.AddRange(daySteps.Where(s => s.Timestamp <= clock.UtcNow));
        }

        await _history.WriteActivityAsync(heartRates, stepCounts, ct);

        return (heartRates.Count, stepCounts.Count);
    }

    /// <summary>
    /// Consumable tracker definitions (sensor, site, reservoir, battery) with
    /// instances aligned to the device-change schedule: each change starts an
    /// instance and completes the previous one, so the newest instance is
    /// running with a realistic age. Definitions are found-or-created by name;
    /// instances are wiped and rebuilt so re-seeding stays consistent with the
    /// regenerated schedule.
    /// </summary>
    private async Task<(int Definitions, int Instances)> SeedTrackersAsync(
        NocturneDbContext db,
        List<DeviceChangeEvent> schedule, Guid? ownerSubjectId, DemoArchetype? archetype, CancellationToken ct)
    {
        if (ownerSubjectId is not { } owner)
            return (0, 0);

        var userId = owner.ToString();
        var existing = await _trackerRepository.GetAllDefinitionsAsync(ct);

        var definitionsCreated = 0;
        var instancesCreated = 0;

        foreach (var spec in DemoDeviceLifecycle.TrackerSpecsFor(archetype))
        {
            var definition = existing.FirstOrDefault(d =>
                string.Equals(d.Name, spec.Name, StringComparison.OrdinalIgnoreCase));

            if (definition is null)
            {
                var seeded = TrackerDefinition.Create(
                    new TrackerDefinitionDraft
                    {
                        Name = spec.Name,
                        Category = spec.Category,
                        Icon = spec.Icon,
                        LifespanHours = spec.LifespanHours,
                        TriggerEventTypes = [spec.TriggerEventType],
                        StartEventType = spec.TriggerEventType,
                        Mode = TrackerMode.Duration,
                    },
                    userId,
                    _time.GetUtcNow().UtcDateTime);
                definition = await _trackerRepository.CreateDefinitionAsync(
                    seeded.Definition
                        ?? throw new InvalidOperationException($"The sample {spec.Name} tracker is not a valid definition: {seeded.Error!.Message}"),
                    ct);
                definitionsCreated++;
            }

            // Rebuild instances from the schedule (idempotent re-seed).
            await _trackerRepository.PurgeInstancesAsync(definition.Id, ct);

            var changes = schedule
                .Where(e => e.EventType == spec.TriggerEventType)
                .OrderBy(e => e.TimestampUtc)
                .ToList();

            Guid? previousInstanceId = null;
            foreach (var change in changes)
            {
                if (previousInstanceId is { } previous)
                {
                    await _trackerRepository.CompleteInstanceAsync(
                        previous, spec.CompletionReason,
                        completedAt: change.TimestampUtc, cancellationToken: ct);
                }

                var instance = await _trackerRepository.StartInstanceAsync(
                    definition.Id, userId,
                    startedAt: change.TimestampUtc, cancellationToken: ct);
                previousInstanceId = instance.Id;
                instancesCreated++;
            }
        }

        return (definitionsCreated, instancesCreated);
    }

    internal static StarterRuleSeed StarterSeedOf(
        AlertRuleSeed seed, IRuleScopeClassifier scopeClassifier, IReadOnlyList<AlertRuleChannelWrite> channels)
    {
        var rule = StarterAlertRules.Build(
            seed.Kind, StarterAlertRules.Of(seed.Kind).DefaultMgdl, AlertRouting.ToYou, scopeClassifier,
            isEnabled: true, channels);
        return new StarterRuleSeed(
            rule with { Rule = rule.Rule with { Description = seed.Description } },
            PreStarterNames[seed.Kind]);
    }

    /// <summary>
    /// A standard alert rule set (urgent low / low / high / signal loss, each
    /// with an in-app channel to <paramref name="ownerSubjectId"/>, and no channel
    /// without one) plus historical excursions and resolved alert
    /// instances taken from the threshold crossings of the generated glucose
    /// stream — so /alerts/history lines up with the chart. Rules are
    /// found by starter kind; their alarm history is wiped and rebuilt. A rule an older seed
    /// named beside a starter rule of its kind is retired, with its history; one that another
    /// rule's condition names is closed and switched off instead, so that reference stays whole.
    /// </summary>
    private async Task<(int Rules, int Excursions)> SeedAlertsAsync(
        NocturneDbContext db,
        Guid tenantId,
        Guid? ownerSubjectId,
        IReadOnlyList<DemoAlertSeeds.GlucoseEpisode> episodes,
        CancellationToken ct)
    {
        IReadOnlyList<AlertRuleChannelWrite> channels = ownerSubjectId is { } owner
            ? [new AlertRuleChannelWrite(ChannelType.InApp, owner.ToString(), AddedBySubjectId: null, StopsAt: null, RecipientSubjectId: null)]
            : [];
        var seeded = await _alertRules.SeedStarterRulesAsync(
            DemoAlertSeeds.Defaults.Select(seed => StarterSeedOf(seed, _scopeClassifier, channels)).ToList(),
            ct);
        var rulesByKind = seeded.RuleIdsByKind;
        var rulesCreated = seeded.Created;

        var seededRuleIds = rulesByKind.Values.ToList();
        var strandedRuleIds = new List<Guid>();
        var referencedRuleIds = new List<Guid>();
        foreach (var strandedId in seeded.StrandedRuleIds)
        {
            var referencing = await _alertReferences.FindReferencingRulesAsync(strandedId, ct);
            (referencing.Count == 0 ? strandedRuleIds : referencedRuleIds).Add(strandedId);
        }
        foreach (var referencedId in referencedRuleIds)
            await _alertRules.SetManagedFieldsAsync(referencedId, new AlertRuleManagedFields(IsEnabled: false), ct);
        if (referencedRuleIds.Count > 0)
            await _alertRetirement.CloseDisabledAsync(referencedRuleIds, tenantId, ct);
        if (strandedRuleIds.Count > 0)
        {
            await using var unit = await DbUnitOfWork.OpenAsync(_contexts, ct);
            await unit.CommitAsync(async token =>
            {
                await _alertRetirement.CloseForDeleteAsync(unit, strandedRuleIds, token);
                await unit.Context.AlertInstances.PurgeAsync(
                    i => i.AlertExcursion != null && strandedRuleIds.Contains(i.AlertExcursion.AlertRuleId), token);
                await unit.Context.AlertExcursions.PurgeAsync(e => strandedRuleIds.Contains(e.AlertRuleId), token);
                var rules = new AlertRuleRepository(unit, _time);
                foreach (var strandedId in strandedRuleIds)
                    await rules.DeleteAsync(strandedId, token);
                await unit.Context.SaveChangesAsync(token);
            }, ct);
        }

        await db.AlertInstances.PurgeAsync(
            i => i.AlertExcursion != null && seededRuleIds.Contains(i.AlertExcursion.AlertRuleId), ct);
        await db.AlertExcursions.PurgeAsync(e => seededRuleIds.Contains(e.AlertRuleId), ct);

        var excursionsCreated = 0;
        foreach (var episode in episodes.OrderByDescending(e => e.StartUtc).Take(MaxAlarmEpisodes))
        {
            if (!rulesByKind.TryGetValue(episode.Kind, out var ruleId))
                continue;

            var excursion = ExcursionOf(episode, tenantId, ruleId);
            db.AlertExcursions.Add(excursion);
            excursionsCreated++;
        }
        await db.SaveChangesAsync(ct);
        await _changes.PublishWrittenAsync([typeof(AlertExcursion)]);

        return (rulesCreated, excursionsCreated);
    }

    internal static AlertExcursionEntity ExcursionOf(DemoAlertSeeds.GlucoseEpisode episode, Guid tenantId, Guid ruleId)
    {
        var acknowledgedAt = episode.AcknowledgedAtUtc;
        var excursion = new AlertExcursionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            AlertRuleId = ruleId,
            StartedAt = episode.StartUtc,
            EndedAt = episode.EndUtc,
            AcknowledgedAt = acknowledgedAt,
            AcknowledgedBy = acknowledgedAt is null ? null : "demo",
            SilencedAt = episode.SilencedAtClose,
        };
        excursion.Instances.Add(new AlertInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            AlertExcursionId = excursion.Id,
            Status = "resolved",
            TriggeredAt = episode.StartUtc,
            ResolvedAt = episode.EndUtc,
            // The engine's wire reason for a threshold clearing naturally.
            ResolutionReason = "hysteresis",
        });
        return excursion;
    }

    internal static IReadOnlyList<InAppNotification> AlarmNotificationsOf(
        IReadOnlyList<DemoAlertSeeds.GlucoseEpisode> episodes, string userId) =>
        episodes
            .Where(e => e.NotifiedAtUtc.HasValue)
            .OrderByDescending(e => e.NotifiedAtUtc)
            .Take(MaxAlarmNotifications)
            .Select(episode => new InAppNotification
            {
                Id = Guid.CreateVersion7(),
                UserId = userId,
                Type = InAppNotificationType.AlertFiring.ToWireString(),
                Category = NotificationCategory.Alert,
                Urgency = AlarmUrgencyOf(episode.Kind),
                Icon = "bell",
                Source = SeededNotificationSource,
                Title = StarterAlertRules.Of(episode.Kind).Name,
                Subtitle = NotificationLabel.AlertResolvedAfterSubtitle.ToWireString(),
                Metadata = new Dictionary<string, object>
                {
                    [NotificationParameters.ResolvedAfterMinutes] = (int)Math.Round((episode.EndUtc - episode.StartUtc).TotalMinutes),
                },
                CreatedAt = episode.NotifiedAtUtc!.Value,
                ReadAt = episode.AcknowledgedAtUtc,
            })
            .ToList();

    internal static FoodEntity BuildFood(DemoLifestyleSeeds.FoodSeed seed, Guid tenantId, int position) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        Name = seed.Name,
        Category = seed.Category,
        Subcategory = seed.Subcategory,
        Portion = seed.Portion,
        Unit = seed.Unit,
        Carbs = seed.Carbs,
        Protein = seed.Protein,
        Fat = seed.Fat,
        Energy = seed.EnergyKilojoules,
        Position = position,
    };

    /// <summary>
    /// The food library (found-or-created by name) and favorites for the owner.
    /// </summary>
    /// <returns>The library by name, and how many foods were created.</returns>
    private async Task<(Dictionary<string, FoodEntity> Foods, int Created)> SeedFoodLibraryAsync(
        NocturneDbContext db, Guid? ownerSubjectId, CancellationToken ct)
    {
        var foodsByName = new Dictionary<string, FoodEntity>(StringComparer.OrdinalIgnoreCase);
        var created = 0;

        var position = 0;
        foreach (var seed in DemoLifestyleSeeds.FoodLibrary)
        {
            position++;
            var food = await db.Foods.FirstOrDefaultAsync(f => f.Name == seed.Name, ct);
            if (food is null)
            {
                food = BuildFood(seed, db.TenantId, position);
                db.Foods.Add(food);
                created++;
            }

            foodsByName[seed.Name] = food;
        }
        await db.SaveChangesAsync(ct);

        // Favorites: the snacks and one dinner, owned by the demo member.
        if (ownerSubjectId is { } owner)
        {
            var userId = owner.ToString();
            var favoriteNames = new[] { "Jelly beans", "Muesli bar", "Homemade pizza slices" };
            foreach (var name in favoriteNames)
            {
                if (!foodsByName.TryGetValue(name, out var food))
                    continue;
                var exists = await db.UserFoodFavorites
                    .AnyAsync(f => f.UserId == userId && f.FoodId == food.Id, ct);
                if (!exists)
                {
                    db.UserFoodFavorites.Add(new UserFoodFavoriteEntity
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = db.TenantId,
                        UserId = userId,
                        FoodId = food.Id,
                    });
                }
            }
            await db.SaveChangesAsync(ct);
        }

        return (foodsByName, created);
    }

    /// <summary>
    /// Per-meal food attribution lines linking library foods to the stored carb intakes of
    /// <paramref name="mealCarbLinks"/>' meals (~60% of meals, as a realistic user would log). Meal timestamps
    /// identify the intakes, and each intake's lines are replaced, so linking a meal again stays consistent.
    /// </summary>
    private async Task LinkMealFoodsAsync(
        NocturneDbContext db,
        SeedingClock clock,
        IReadOnlyList<(DateTime Time, string MealName)> mealCarbLinks,
        Dictionary<string, FoodEntity> foodsByName,
        CancellationToken ct)
    {
        if (mealCarbLinks.Count == 0)
            return;

        var mealTimes = mealCarbLinks.Select(m => m.Time).ToList();
        var intakes = await db.CarbIntakes
            .Where(c => mealTimes.Contains(c.Timestamp))
            .Select(c => new { c.Id, c.Timestamp, c.Carbs })
            .ToListAsync(ct);
        var linkedIntakeIds = intakes.Select(i => i.Id).ToList();
        var breakdowns = new List<TreatmentFood>();

        foreach (var (time, mealName) in mealCarbLinks)
        {
            // Deterministic rolls key on the meal's local calendar day,
            // like every other demo stream (the UTC day differs east of
            // Greenwich).
            var localMeal = clock.Demo.ToLocal(time);
            if (DayScenarios.Roll(localMeal.Date, $"food-link:{localMeal.Hour}", 100) >= 60)
                continue;

            var intake = intakes.FirstOrDefault(i => i.Timestamp == time);
            if (intake is null)
                continue;

            foreach (var seed in DemoLifestyleSeeds.MealFoodsFor(localMeal.Date, mealName))
            {
                if (!foodsByName.TryGetValue(seed.Name, out var food))
                    continue;
                breakdowns.Add(new TreatmentFood
                {
                    Id = Guid.CreateVersion7(),
                    CarbIntakeId = intake.Id,
                    FoodId = food.Id,
                    Portions = seed.Carbs > 0 ? Math.Round((intake.Carbs / seed.Carbs).ToDecimal(), 2) : 1,
                    Carbs = intake.Carbs.ToDecimal(),
                });
            }
        }
        await _treatmentFoods.ReplaceForCarbIntakesAsync(linkedIntakeIds, breakdowns, ct);
    }

    /// <summary>
    /// A legacy "Temp Basal" treatment carries no scheduled rate, so neither does
    /// its decomposed TempBasal. Basal analysis then cannot say whether a temp ran
    /// above or below schedule. The seeder knows the schedule it seeded, so it
    /// stamps it on its own temps after decomposition.
    /// </summary>
    private Task StampTempBasalScheduledRatesAsync(
        SeedingClock clock,
        string dataSource, double baseRate, CancellationToken ct) =>
        _tempBasals.StampScheduledRatesAsync(
            dataSource, start => DemoTherapyProfile.ScheduledRateAt(clock.Demo.ToLocal(start), baseRate), ct);

    /// <summary>
    /// State spans for the window: pump mode with manual/exercise windows, workout
    /// overrides and temporary targets, illness runs, and the travel span; and the
    /// seeded therapy profile's activation over the whole window. Rows carrying our
    /// data source are wiped and rebuilt (idempotent re-seed).
    /// </summary>
    private async Task<int> SeedStateSpansAsync(
        SeedingClock clock, int days, string dataSource, DemoArchetype? archetype, CancellationToken ct)
    {
        var localToday = clock.LocalToday;
        await _profileActivations.ReplaceByDataSourceAsync(
            dataSource,
            [
                new Nocturne.Core.Models.V4.ProfileActivation
                {
                    Timestamp = clock.ToUtc(localToday.AddDays(-days)),
                    Phase = Nocturne.Core.Models.V4.ProfileActivationPhase.Requested,
                    Origin = Nocturne.Core.Models.V4.ProfileActivationOrigin.User,
                    BaseProfileName = DemoTherapyProfile.ProfileName,
                    DataSource = dataSource,
                },
            ],
            ct);

        var spans = DemoLifestyleSeeds.BuildSpans(localToday, days, clock.LocalNow, archetype);
        await _stateSpans.ReplaceBySourceAsync(
            dataSource,
            spans.Select(seed => new StateSpan
            {
                Category = seed.Category,
                State = seed.State,
                StartTimestamp = clock.ToUtc(seed.StartLocal),
                EndTimestamp = seed.EndLocal is { } end ? clock.ToUtc(end) : null,
                Source = dataSource,
                Metadata = seed.Metadata?.ToDictionary(pair => pair.Key, pair => pair.Value),
            }).ToList(),
            WriteOrigin.Backfill,
            ct);

        return spans.Count;
    }

    internal sealed record DeviceSeed(
        Nocturne.Core.Models.V4.DeviceCategory Category,
        string Manufacturer,
        string Model,
        Nocturne.Core.Models.V4.AidAlgorithm? Aid,
        string? Serial,
        int? Rank = null);

    internal static readonly DeviceSeed[] DeviceRoster =
    [
        // Stryker disable once String : display data; no rule reads a seeded device's manufacturer or model
        new(Nocturne.Core.Models.V4.DeviceCategory.CGM, "Dexcom", "G7", null, DemoCoverageSeeds.PrimaryCgmSerial, Rank: 0),
        // Stryker disable once String : display data; no rule reads a seeded device's manufacturer or model
        new(Nocturne.Core.Models.V4.DeviceCategory.CGM, "Dexcom", "G6", null, DemoCoverageSeeds.ComparisonCgmSerial, Rank: 1),
        new(Nocturne.Core.Models.V4.DeviceCategory.InsulinPump, "Insulet", "Omnipod DASH",
            Nocturne.Core.Models.V4.AidAlgorithm.Trio, null),
        new(Nocturne.Core.Models.V4.DeviceCategory.GlucoseMeter, "Ascensia", "Contour Next One", null, null),
    ];

    /// <summary>
    /// The roster of <paramref name="archetype"/>: the host's, less the pump of a person who has none and the
    /// AID algorithm of one whose pump no loop drives.
    /// </summary>
    internal static IEnumerable<DeviceSeed> DevicesFor(DemoArchetype? archetype) => DeviceRoster
        .Where(seed => seed.Category != Nocturne.Core.Models.V4.DeviceCategory.InsulinPump || archetype?.HasPump != false)
        .Select(seed => archetype?.RunsLoop == false ? seed with { Aid = null } : seed);

    internal static PatientDeviceEntity BuildDevice(DeviceSeed seed, Guid tenantId, DateOnly today) => new()
    {
        Id = Nocturne.Core.Models.V4.PatientDeviceIds.Next(),
        TenantId = tenantId,
        DeviceCategory = seed.Category.ToString(),
        Manufacturer = seed.Manufacturer,
        Model = seed.Model,
        SerialNumber = seed.Serial,
        AidAlgorithm = seed.Aid?.ToString(),
        Rank = seed.Rank,
        StartDate = today.AddMonths(-8),
        IsCurrent = true,
    };

    /// <summary>
    /// The patient record singleton, the device roster (CGM, pod, meter), and
    /// the current insulin — the /settings/patient page and device attribution
    /// context. Only unset fields are filled. A report read during seeding
    /// creates an empty record through the API's get-or-create, and a re-seed
    /// must not overwrite the user's own edits. A CGM given a rank by a re-seed
    /// requests the glucose stream's history walk.
    /// </summary>
    private async Task SeedPatientProfileAsync(
        NocturneDbContext db, SeedingClock clock, DemoArchetype? archetype, CancellationToken ct)
    {
        var record = await db.PatientRecords.FirstOrDefaultAsync(ct);
        if (record is null)
        {
            record = new PatientRecordEntity { Id = Guid.CreateVersion7(), TenantId = db.TenantId };
            db.PatientRecords.Add(record);
        }
        record.PreferredName ??= "Demo";
        record.DiabetesType ??= "type1";
        record.DiagnosisDate ??= new DateOnly(2014, 3, 12);
        record.DateOfBirth ??= new DateOnly(1992, 4, 17);
        record.Timezone ??= clock.ZoneId;

        var cgmReranked = false;
        foreach (var seed in DevicesFor(archetype))
        {
            var existing = await db.PatientDevices
                .FirstOrDefaultAsync(d => d.Manufacturer == seed.Manufacturer && d.Model == seed.Model, ct);
            if (existing is null)
                db.PatientDevices.Add(BuildDevice(seed, db.TenantId, DateOnly.FromDateTime(clock.LocalToday)));
            else
            {
                if (existing.SerialNumber is null && seed.Serial is not null)
                    existing.SerialNumber = seed.Serial;
                if (existing.Rank is null && seed.Rank is not null)
                {
                    existing.Rank = seed.Rank;
                    cgmReranked |= seed.Category == Nocturne.Core.Models.V4.DeviceCategory.CGM;
                }
            }
        }

        if (!await db.PatientInsulins.AnyAsync(ct))
        {
            db.PatientInsulins.Add(new PatientInsulinEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = db.TenantId,
                InsulinCategory = "RapidActing",
                Name = "Humalog",
                IsCurrent = true,
                Dia = 4.0,
                Peak = 75,
                Curve = "rapid-acting",
                Concentration = 100,
                Role = "Bolus",
                IsPrimary = true,
            });
        }

        await db.ExecuteInTransactionAsync(async token =>
        {
            // Stryker disable once Statement : a later save of this context writes the same rows, so no test can tell this save apart
            await db.SaveChangesAsync(token);
            if (cgmReranked)
                await JobLedgerRepository.RequestInTransactionAsync(db, ISensorGlucoseRepository.RecomputeStreamsRequestedJob, token);
        }, ct);
    }

    /// <summary>
    /// Leaves the newest planted compression low pending, accepts the next and dismisses the one
    /// after, walking back past the nights the detector did not flag.
    /// </summary>
    /// <remarks>
    /// The detector rejects a drop the insulin and carbs on board explain, and the random overnight
    /// trace sometimes leaves enough on board, so a planted low is not found on every night. A night
    /// whose artifact is still ahead of the run, or that already holds an active suggestion from
    /// another source, yields none either.
    /// </remarks>
    private async Task SeedCompressionLowReviewsAsync(SeedingClock clock, int days, CancellationToken ct)
    {
        var nights = Enumerable.Range(0, days)
            .Select(offset => DateOnly.FromDateTime(clock.LocalToday.AddDays(-offset)))
            .Where(night => DemoCoverageSeeds.CompressionArtifactEndedBy(night, clock.Demo, clock.UtcNow));
        var planted = new List<CompressionLowSuggestion>();
        foreach (var night in nights)
        {
            var nadirMills = DemoCoverageSeeds.CompressionNadirMills(night, clock.Demo);
            var suggestion = (await DemoSuggestionsForNightAsync(night, ct)).FirstOrDefault(demo =>
                demo.StartMills <= nadirMills && demo.EndMills >= nadirMills);
            if (suggestion is null)
                continue;

            planted.Add(suggestion);
            if (planted.Count == 3)
                break;
        }

        if (planted.ElementAtOrDefault(1) is { Status: CompressionLowStatus.Pending } accepted)
            await _compressionLowService.AcceptSuggestionAsync(
                accepted.Id, accepted.StartMills, accepted.EndMills, ct, demoSeed: true);
        if (planted.ElementAtOrDefault(2) is { Status: CompressionLowStatus.Pending } dismissed)
            await _compressionLowService.DismissSuggestionAsync(dismissed.Id, ct);
    }

    /// <summary>
    /// The demo's suggestions for <paramref name="night"/>, detecting it first when a previous seed
    /// left none there.
    /// </summary>
    private async Task<List<CompressionLowSuggestion>> DemoSuggestionsForNightAsync(DateOnly night, CancellationToken ct)
    {
        var existing = (await _compressionLowService.GetSuggestionsAsync(null, night, ct))
            .ToList();
        var existingDemo = existing
            .Where(suggestion => suggestion.DataSource == Nocturne.Core.Constants.DataSources.DemoService)
            .OrderBy(suggestion => suggestion.StartMills)
            .ToList();
        if (existingDemo.Count > 0)
            return existingDemo;

        var existingIds = existing.Select(suggestion => suggestion.Id).ToHashSet();
        await _compressionLowDetectionService.DetectForNightAsync(night, ct);
        var detected = (await _compressionLowService.GetSuggestionsAsync(
                CompressionLowStatus.Pending, night, ct))
            .Where(suggestion => !existingIds.Contains(suggestion.Id))
            .OrderBy(suggestion => suggestion.StartMills)
            .ToList();
        foreach (var suggestion in detected)
        {
            var readings = await _entryService.GetEntriesAsync(
                find: $"{{\"mills\":{{\"$gte\":{suggestion.StartMills - 900_000},\"$lte\":{suggestion.EndMills + 900_000}}}}}",
                count: 1000,
                skip: 0,
                cancellationToken: ct);
            var candidateReadings = readings.Where(entry => entry.GlucoseMgdl() > 0).ToList();
            if (candidateReadings.Count == 0 || candidateReadings.Any(entry =>
                    entry.DataSource != Nocturne.Core.Constants.DataSources.DemoService))
                continue;

            suggestion.DataSource = Nocturne.Core.Constants.DataSources.DemoService;
            await _compressionLowRepository.SetDataSourceAsync(suggestion.Id, suggestion.DataSource, ct);
        }
        return detected
            .Where(suggestion => suggestion.DataSource == Nocturne.Core.Constants.DataSources.DemoService)
            .ToList();
    }

    private async Task SeedLabHbA1cAsync(NocturneDbContext db, SeedingClock clock, string dataSource, CancellationToken ct)
    {
        var localToday = clock.LocalToday;
        if (dataSource != Nocturne.Core.Constants.DataSources.DemoService)
            return;

        const string note = "Demo lab result";
        if (await db.LabHbA1cResults.AnyAsync(result => result.Note == note, ct))
            return;

        foreach (var (monthsAgo, value) in new[] { (12, 7.2), (6, 6.9), (0, 6.8) })
        {
            db.LabHbA1cResults.Add(new LabHbA1cResultEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = db.TenantId,
                MeasuredAt = DateTime.SpecifyKind(localToday.AddMonths(-monthsAgo), DateTimeKind.Utc),
                ValuePercent = value,
                Note = note,
                CreatedAt = clock.UtcNow,
            });
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Weekly Sunday-morning weigh-ins with a deterministic sync key.</summary>
    internal static async Task SeedBodyWeightAsync(
        NocturneDbContext db,
        SeedingClock clock, int days, string dataSource, CancellationToken ct)
    {
        var localToday = clock.LocalToday;
        var existing = (await db.BodyWeights
                .AsNoTracking()
                .Where(w => w.DataSource == dataSource)
                .Select(w => w.SyncIdentifier)
                .ToListAsync(ct))
            .ToHashSet();

        for (var d = 0; d <= days; d++)
        {
            var day = localToday.AddDays(-d);
            if (day.DayOfWeek != DayOfWeek.Sunday)
                continue;

            var syncId = $"demo-weight-{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
            if (existing.Contains(syncId))
                continue;

            var weighIn = day.AddHours(7).AddMinutes(DayScenarios.Roll(day, "weigh-in", 40));
            if (weighIn > clock.LocalNow)
                continue;

            db.BodyWeights.Add(new BodyWeightEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = db.TenantId,
                Mills = new DateTimeOffset(clock.ToUtc(weighIn)).ToUnixTimeMilliseconds(),
                WeightKg = DemoLifestyleSeeds.WeightKgOn(day).ToDecimal(),
                Device = "Demo Scale",
                DataSource = dataSource,
                SyncIdentifier = syncId,
            });
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The timezone timeline: home zone from the window start, with a
    /// five-day trip (matching the Travel state span) three weeks back.
    /// EffectiveFrom is a local wall-clock value (Kind=Unspecified), matching
    /// <c>TimezoneTimelineService</c>. Created only when the timeline is empty.
    /// </summary>
    internal static async Task SeedTimezoneTimelineAsync(NocturneDbContext db, SeedingClock clock, int days, CancellationToken ct)
    {
        var localToday = clock.LocalToday;
        if (await db.TimezoneTimeline.AnyAsync(ct))
            return;

        var home = clock.ZoneId;
        var windowStart = localToday.AddDays(-days);
        var tripStart = localToday.AddDays(-DemoLifestyleSeeds.TripStartDaysAgo).AddHours(14);
        var tripEnd = tripStart.AddDays(DemoLifestyleSeeds.TripLengthDays).AddHours(-4);

        db.TimezoneTimeline.Add(new TimezoneTimelineEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = db.TenantId,
            EffectiveFrom = DateTime.SpecifyKind(windowStart, DateTimeKind.Unspecified),
            Timezone = home,
        });

        if (tripStart > windowStart && tripEnd < clock.LocalNow)
        {
            db.TimezoneTimeline.Add(new TimezoneTimelineEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = db.TenantId,
                EffectiveFrom = DateTime.SpecifyKind(tripStart, DateTimeKind.Unspecified),
                Timezone = DemoLifestyleSeeds.TripTimezone,
            });
            db.TimezoneTimeline.Add(new TimezoneTimelineEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = db.TenantId,
                EffectiveFrom = DateTime.SpecifyKind(tripEnd, DateTimeKind.Unspecified),
                Timezone = home,
            });
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// One historical, already-cleared DND window so the alerts pages show a
    /// worked example without suppressing the demo's live alerts. False when the tenant already has a
    /// window, and none is written.
    /// </summary>
    internal static async Task<bool> SeedDndWindowAsync(NocturneDbContext db, SeedingClock clock, CancellationToken ct)
    {
        if (await db.DndWindows.AnyAsync(ct))
            return false;

        var start = clock.LocalToday.AddDays(-1).AddHours(22.5);
        db.DndWindows.Add(new DndWindowEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = db.TenantId,
            Scope = DndScope.All,
            StartedAt = clock.ToUtc(start),
            EndsAt = clock.ToUtc(start.AddHours(8.5)),
            ClearedAt = clock.ToUtc(start.AddHours(8.2)),
            ClearedBy = "demo",
            Source = "web",
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The default clock face for the owner, found-or-created by name.</summary>
    private async Task<int> SeedClockFacesAsync(NocturneDbContext db, Guid? ownerSubjectId, CancellationToken ct)
    {
        if (ownerSubjectId is not { } owner)
            return 0;

        var userId = owner.ToString();
        var exists = await db.ClockFaces.AnyAsync(c => c.UserId == userId, ct);
        if (exists)
            return 0;

        var ownerPreferences = (await _subjects.GetAsync(owner, ct))?.Preferences;

        db.ClockFaces.Add(new ClockFaceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = db.TenantId,
            UserId = userId,
            Name = "Bedside Clock",
            ConfigJson = ClockFaceService.Serialize(
                ClockFaceConfig.Starter(UserDisplayPreferences.Deserialize(ownerPreferences))),
        });
        await db.SaveChangesAsync(ct);
        return 1;
    }

    internal static NotificationUrgency AlarmUrgencyOf(StarterAlertKind kind) =>
        kind == StarterAlertKind.UrgentLow ? NotificationUrgency.Urgent : NotificationUrgency.Warn;

    /// <summary>
    /// In-app notifications mirroring the most recent seeded alarm episodes
    /// (read where the excursion was acknowledged), so /notifications shows the
    /// same story as /alerts/history. Rebuilt per seed via the data source tag.
    /// </summary>
    private async Task<int> SeedNotificationsAsync(
        Guid? ownerSubjectId,
        IReadOnlyList<DemoAlertSeeds.GlucoseEpisode> episodes,
        CancellationToken ct)
    {
        if (ownerSubjectId is not { } owner)
            return 0;

        var userId = owner.ToString();
        var seeded = AlarmNotificationsOf(episodes, userId);

        await _notifications.ReplaceBySourceAsync(userId, SeededNotificationSource, seeded, ct);
        return seeded.Count;
    }
}
