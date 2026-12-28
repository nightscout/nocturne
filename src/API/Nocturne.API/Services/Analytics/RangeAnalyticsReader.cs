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

/// <summary>
/// The target range schedule in force (<see cref="ITargetRangeResolver.FindPermanentScheduleAsync"/>) and the time a window's readings spent against it,
/// null where <see cref="IStatisticsService.CalculatePersonalRangeTime"/> has no answer.
/// </summary>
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
    ITargetRangeResolver targetRanges,
    InsulinDeliveryReader insulinDelivery,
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
        var boluses = insulinDelivery.GivenSoFar(await treatments.ManualBoluses);
        var carbs = await treatments.Carbs;
        var devices = await devicesTask;

        var clock = await tenantClock.ResolveAsync(ct);
        var analysis = Analyse(entries, startDt, endDt, population, clock, boluses, carbs);
        // The schedule is local clock time, so it is placed in the tenant clock's zone.
        var personalRange = await ReadPersonalRangeAsync(entries, clock.Zone, endDt, ct);

        return new ReportAnalysisResult
        {
            Analysis = analysis,
            AveragedStats = statisticsService.CalculateAveragedStats(entries, clock.Zone, population).ToList(),
            HourlyBandThresholds = statisticsService.HourlyBandThresholds(population),
            ContributingDevices = statisticsService.CalculateContributingDevices(readingCounts, devices).ToList(),
            PersonalRange = personalRange?.Time,
            PersonalTargetSteps = PersonalTargetSteps(personalRange?.Schedule, analysis.TimeInRange.Thresholds),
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
    /// The tenant's target range schedule in force at the window's end, <paramref name="at"/>, and the time
    /// <paramref name="entries"/> spent against it (<see cref="ReadScheduleAsync"/>, <see cref="PersonalRange"/>).
    /// </summary>
    public async Task<PersonalRangeRead?> ReadPersonalRangeAsync(
        IEnumerable<SensorGlucose> entries, TimeZoneInfo? tenantTimeZone, DateTime at, CancellationToken ct) =>
        PersonalRange(await ReadScheduleAsync(at, ct), entries, tenantTimeZone);

    /// <summary>
    /// The target range schedule in force at <paramref name="at"/> (<see cref="ITargetRangeResolver.FindPermanentScheduleAsync"/>),
    /// or null when none is set or the store could not be read: the personal range is an extra of the report, so a failed read leaves it
    /// out rather than failing the analysis.
    /// </summary>
    public Task<TargetRangeSchedule?> ReadScheduleAsync(DateTime at, CancellationToken ct) =>
        ReadScheduleFromAsync(targetRanges, logger, at, ct);

    /// <summary>
    /// <see cref="ReadScheduleAsync"/> through <paramref name="targetRanges"/>, for the readers that
    /// leave the target range out of their figures when the store fails.
    /// </summary>
    internal static async Task<TargetRangeSchedule?> ReadScheduleFromAsync(
        ITargetRangeResolver targetRanges, ILogger logger, DateTime at, CancellationToken ct)
    {
        try
        {
            return await targetRanges.FindPermanentScheduleAsync(at.AsUtc().ToMills(), ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "Could not read the target range schedule; the target range is left out");
            return null;
        }
    }

    /// <summary>
    /// The points at which <paramref name="schedule"/> changes the target range, in order of time of day,
    /// the first at midnight. None where it has no entries or never leaves <paramref name="consensus"/>.
    /// </summary>
    public static List<PersonalTargetStep> PersonalTargetSteps(TargetRangeSchedule? schedule, GlycemicThresholds? consensus)
    {
        if (schedule is null)
            return [];

        var starts = schedule.Entries
            .Select(e => ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time))
            .Append(0)
            .Distinct()
            .Order();
        var steps = new List<PersonalTargetStep>();
        foreach (var start in starts)
        {
            if (ScheduleResolution.FindRangeAtTime(schedule.Entries, start) is not var (low, high))
                return [];
            steps.Add(new PersonalTargetStep { StartSeconds = start, Low = low, High = high });
        }

        return consensus is not null && steps.All(s => s.Low == consensus.TargetBottom && s.High == consensus.TargetTop)
            ? []
            : steps;
    }

    /// <summary>The time <paramref name="entries"/> spent against <paramref name="schedule"/>, or null when it has no entries.</summary>
    public PersonalRangeRead? PersonalRange(
        TargetRangeSchedule? schedule, IEnumerable<SensorGlucose> entries, TimeZoneInfo? tenantTimeZone) =>
        schedule is { Entries.Count: > 0 }
            ? new PersonalRangeRead(schedule, statisticsService.CalculatePersonalRangeTime(entries, schedule.Entries, tenantTimeZone))
            : null;
}
