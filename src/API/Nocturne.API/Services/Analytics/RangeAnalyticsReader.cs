using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Analytics;

/// <summary>A window's <see cref="ReportAnalysisResult"/> and its insulin delivery figures.</summary>
public sealed record RangeReads(ReportAnalysisResult Analytics, InsulinDeliveryStatistics InsulinDelivery);

/// <summary>The target range schedule in force (<see cref="ActiveTargetRange"/>) and the time a window's readings spent against it.</summary>
/// <param name="Time">Null where <see cref="IStatisticsService.CalculatePersonalRangeTime"/> has no answer.</param>
public sealed record PersonalRangeRead(TargetRangeSchedule Schedule, PersonalRangeTimeInRange? Time);

/// <summary>
/// Reads the glucose, manual boluses, carb intakes and patient devices of a window and runs
/// <see cref="IStatisticsService.AnalyzeGlucoseDataExtended"/> and
/// <see cref="IStatisticsService.CalculateAveragedStats"/> over them.
/// </summary>
/// <remarks>
/// <see cref="ReadAsync"/> reads every part. <see cref="ReadGlucoseAsync"/>, <see cref="Analyse"/> and
/// <see cref="ReadPersonalRangeAsync"/> are its steps, for a caller that may read only some of the
/// record categories: each step reads one category, or none.
/// </remarks>
public sealed class RangeAnalyticsReader(
    ISensorGlucoseRepository sensorGlucoseRepository,
    IBolusRepository bolusRepository,
    ICarbIntakeRepository carbIntakeRepository,
    IPatientDeviceRepository patientDeviceRepository,
    IStatisticsService statisticsService,
    TenantClockResolver tenantClock,
    IActiveProfileResolver activeProfileResolver,
    ITargetRangeScheduleRepository targetRangeScheduleRepository,
    InsulinDeliveryReader insulinDelivery,
    TimeProvider timeProvider,
    ILogger<RangeAnalyticsReader> logger)
{
    public Task<ReportAnalysisResult> ReadAsync(
        DateTime startDate,
        DateTime endDate,
        DiabetesPopulation population,
        Guid? patientDeviceId,
        CancellationToken ct) =>
        ReadCoreAsync(startDate, endDate, population, patientDeviceId, treatments: null, ct);

    /// <summary>
    /// The window's analytics and insulin delivery, which both need its manual boluses and carbs:
    /// those are read once and shared.
    /// </summary>
    public async Task<RangeReads> ReadWithInsulinDeliveryAsync(
        DateTime startDate, DateTime endDate, DiabetesPopulation population, CancellationToken ct)
    {
        var treatments = TreatmentRangeReads.Start(
            bolusRepository,
            carbIntakeRepository,
            startDate.AsUtc(),
            endDate.AsUtc(),
            ct);

        var analytics = ReadCoreAsync(startDate, endDate, population, patientDeviceId: null, treatments, ct);
        var delivery = insulinDelivery.ReadAsync(startDate, endDate, ct, treatments);

        await Task.WhenAll(analytics, delivery);

        return new RangeReads(await analytics, (await delivery).Statistics);
    }

    private async Task<ReportAnalysisResult> ReadCoreAsync(
        DateTime startDate,
        DateTime endDate,
        DiabetesPopulation population,
        Guid? patientDeviceId,
        TreatmentRangeReads? treatments,
        CancellationToken ct)
    {
        var startDt = startDate.AsUtc();
        var endDt = endDate.AsUtc();

        treatments ??= TreatmentRangeReads.Start(bolusRepository, carbIntakeRepository, startDt, endDt, ct);

        var glucoseTask = ReadGlucoseAsync(sensorGlucoseRepository, startDt, endDt, ct, patientDeviceId);
        var countsTask = sensorGlucoseRepository.CountByPatientDeviceAsync(startDt, endDt, patientDeviceId, ct);
        var devicesTask = patientDeviceRepository.GetByDateRangeAsync(startDt, endDt, ct: ct);

        await Task.WhenAll(glucoseTask, countsTask, treatments.ManualBoluses, treatments.Carbs, devicesTask);

        var entries = (await glucoseTask).ToList();
        var readingCounts = await countsTask;
        var boluses = await treatments.ManualBoluses;
        var carbs = await treatments.Carbs;
        var devices = await devicesTask;

        var clock = await tenantClock.ResolveAsync(ct);
        var analysis = Analyse(entries, startDt, endDt, population, clock, boluses, carbs);

        return new ReportAnalysisResult
        {
            Analysis = analysis,
            AveragedStats = statisticsService.CalculateAveragedStats(entries, clock.Zone).ToList(),
            HourlyBandThresholds = statisticsService.HourlyBandThresholds,
            ContributingDevices = statisticsService.CalculateContributingDevices(readingCounts, devices).ToList(),
            PersonalRange = (await ReadPersonalRangeAsync(entries, clock.Zone, ct))?.Time,
            PersonalTargetByHour = PersonalTargetByHour(
                await ReadScheduleAsync(ct, at: endDt), analysis.TimeInRange.Thresholds),
            TimeZoneUnavailableReason = clock.Reason,
        };
    }

    /// <summary>
    /// The window's readings, uncapped: any limit truncates a dense tenant's window and skews every
    /// figure computed from it. Without <paramref name="patientDeviceId"/> they are the canonical
    /// stream's, never blended CGMs; one device's own series is read whole.
    /// </summary>
    public static Task<IEnumerable<SensorGlucose>> ReadGlucoseAsync(
        ISensorGlucoseRepository repository, DateTime startUtc, DateTime endUtc, CancellationToken ct, Guid? patientDeviceId = null) =>
        repository.GetForAnalyticsAsync(
            startUtc, endUtc, null, null, int.MaxValue, descending: false, patientDeviceId: patientDeviceId, ct: ct,
            streams: patientDeviceId is null ? GlucoseStreams.Canonical : GlucoseStreams.All);

    /// <summary>
    /// <see cref="IStatisticsService.AnalyzeGlucoseDataExtended"/> over the window's readings, annotated
    /// by <paramref name="clock"/>.
    /// </summary>
    /// <remarks>
    /// <paramref name="boluses"/> and <paramref name="carbs"/> fill only
    /// <see cref="ExtendedGlucoseAnalytics.TreatmentSummary"/>, which is null without them; no glucose
    /// figure reads them.
    /// </remarks>
    public ExtendedGlucoseAnalytics Analyse(
        IEnumerable<SensorGlucose> entries,
        DateTime startUtc,
        DateTime endUtc,
        DiabetesPopulation population,
        TenantClock clock,
        IEnumerable<Bolus>? boluses = null,
        IEnumerable<CarbIntake>? carbs = null) =>
        clock.Annotate(
            statisticsService.AnalyzeGlucoseDataExtended(
                entries,
                boluses ?? [],
                carbs ?? [],
                StatisticsService.WindowDays(startUtc, endUtc),
                startUtc,
                endUtc,
                population,
                timeZone: clock.Zone),
            StatisticsService.WindowDays(startUtc, endUtc, clock.Zone));

    /// <summary>
    /// The tenant's target range schedule and the time <paramref name="entries"/> spent against it
    /// (<see cref="ReadScheduleAsync"/>, <see cref="PersonalRange"/>).
    /// </summary>
    public async Task<PersonalRangeRead?> ReadPersonalRangeAsync(
        IEnumerable<SensorGlucose> entries, TimeZoneInfo? tenantTimeZone, CancellationToken ct) =>
        PersonalRange(await ReadScheduleAsync(ct), entries, tenantTimeZone);

    /// <summary>
    /// The target range schedule in force, or null when none is set or the store could not be read: the
    /// personal range is an extra of the report, so a failed read leaves it out rather than failing the analysis.
    /// </summary>
    public async Task<TargetRangeSchedule?> ReadScheduleAsync(CancellationToken ct, DateTimeOffset? at = null)
    {
        try
        {
            return await ActiveTargetRange.ScheduleAsync(activeProfileResolver, targetRangeScheduleRepository, timeProvider, ct, at);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "Could not read the target range schedule; the personal range is left out");
            return null;
        }
    }

    /// <summary>
    /// The range <paramref name="schedule"/> gives at each hour of the day, or none where it has no
    /// entries or gives <paramref name="consensus"/> at every hour.
    /// </summary>
    public static List<PersonalTargetHour> PersonalTargetByHour(TargetRangeSchedule? schedule, GlycemicThresholds? consensus)
    {
        if (schedule is null)
            return [];

        var hours = new List<PersonalTargetHour>(24);
        for (var hour = 0; hour < 24; hour++)
        {
            if (ScheduleResolution.FindRangeAtTime(schedule.Entries, hour * 3600) is not var (low, high))
                return [];
            hours.Add(new PersonalTargetHour { Hour = hour, Low = low, High = high });
        }

        return consensus is not null && hours.All(h => h.Low == consensus.TargetBottom && h.High == consensus.TargetTop) ? [] : hours;
    }

    /// <summary>The time <paramref name="entries"/> spent against <paramref name="schedule"/>, or null when it has no entries.</summary>
    public PersonalRangeRead? PersonalRange(
        TargetRangeSchedule? schedule, IEnumerable<SensorGlucose> entries, TimeZoneInfo? tenantTimeZone) =>
        schedule is { Entries.Count: > 0 }
            ? new PersonalRangeRead(schedule, statisticsService.CalculatePersonalRangeTime(entries, schedule.Entries, tenantTimeZone))
            : null;
}
