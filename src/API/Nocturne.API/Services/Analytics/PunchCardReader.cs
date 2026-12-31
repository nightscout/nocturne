using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// <see cref="IStatisticsService.CalculatePunchCard"/> and the records it was computed from.
/// </summary>
/// <param name="Card">The card.</param>
/// <param name="Glucose">The canonical readings it covers.</param>
/// <param name="Insulin">The insulin records read; none when the caller asked for no treatments.</param>
/// <param name="Carbs">The carb intakes read.</param>
/// <param name="ScheduleRead">Whether the profile's basal schedule was read to count the basal.</param>
public sealed record PunchCardRead(
    PunchCardResponse Card,
    List<SensorGlucose> Glucose,
    InsulinRecords Insulin,
    List<CarbIntake> Carbs,
    bool ScheduleRead)
{
    /// <summary>The insulin and carb records read; zero when the caller asked for none.</summary>
    public int TreatmentRecordCount =>
        Insulin.ManualBoluses.Count + Insulin.AlgorithmBoluses.Count + Insulin.TempBasals.Count
        + Insulin.BasalInjections.Count + Carbs.Count;
}

/// <summary>
/// Reads the canonical glucose and, where the caller may see them, the insulin and carb records of a
/// span of the tenant's calendar days (<see cref="StatisticsService.PunchCardRange"/>) in one batch,
/// and runs <see cref="IStatisticsService.CalculatePunchCard"/> over them, the basal schedule counted for the time a
/// pump reported nothing (<see cref="InsulinDeliveryReader.DeliverAsync"/>).
/// </summary>
public sealed class PunchCardReader(
    ISensorGlucoseRepository sensorGlucoseRepository,
    ICarbIntakeRepository carbIntakeRepository,
    InsulinDeliveryReader insulinDelivery,
    IStateSpanRepository stateSpans,
    IStatisticsService statisticsService,
    TimeProvider timeProvider)
{
    /// <param name="treatments">
    /// False for a caller that may not see insulin or carbs: none is read, and every carb, insulin and
    /// ratio figure of the card is null.
    /// </param>
    /// <param name="schedule">
    /// False for a caller that may not read therapy settings: the basal schedule does not count for the time a pump
    /// reported nothing, and the card's basal is then not exact (<see cref="PunchCardResponse.IsBasalEstimated"/>).
    /// </param>
    /// <param name="excludedDays">
    /// Whether to look for the days whose readings are all left out (<see cref="PunchCardDay.HasOnlyExcludedReadings"/>);
    /// false for a caller that may not read glucose, whom an exclusion is not shown to.
    /// </param>
    /// <param name="startDate">First local day of the card.</param>
    /// <param name="endDate">Last local day of the card, inclusive.</param>
    /// <param name="timeZone">The tenant zone that bounds each day.</param>
    /// <param name="ct">Cancels the reads.</param>
    public async Task<PunchCardRead> ReadAsync(
        DateOnly startDate, DateOnly endDate, TimeZoneInfo timeZone, bool treatments, bool schedule, bool excludedDays,
        CancellationToken ct)
    {
        var (startUtc, endUtc) = StatisticsService.PunchCardRange(startDate, endDate, timeZone);

        var glucoseTask = RangeAnalyticsReader.ReadGlucoseAsync(sensorGlucoseRepository, startUtc, endUtc, ct);
        var carbTask = treatments
            ? carbIntakeRepository.GetAsync(startUtc, endUtc, null, null, int.MaxValue, descending: false, ct: ct)
            : Task.FromResult(Enumerable.Empty<CarbIntake>());

        var insulin = treatments
            ? await insulinDelivery.ReadRecordsAsync(startUtc, endUtc, ct, glucoseTask, carbTask)
            : new InsulinRecords([], [], BasalRecords.None(startUtc, endUtc));

        var glucose = (await glucoseTask).ToList();
        var carbs = (await carbTask).ToList();

        var records = new InsulinDeliveryRecords(insulin, carbs);
        var (basal, _) = await insulinDelivery.DeliverTotalAsync(
            records,
            startUtc,
            endUtc,
            treatments ? insulinDelivery.ScheduleOver(startUtc, endUtc, readable: schedule) : BasalScheduleAccess.NotReadable,
            ct);

        var card = statisticsService.CalculatePunchCard(
            glucose,
            insulin.ManualBoluses,
            insulin.AlgorithmBoluses,
            carbs,
            basal.TempBasals,
            basal.Suspensions,
            basal.InjectionsGiven,
            startDate,
            endDate,
            timeZone,
            timeProvider.GetUtcNow(),
            ct);
        if (treatments)
        {
            card.IsBasalEstimated = basal.IsEstimated;
            foreach (var day in card.Months.SelectMany(m => m.Days))
            {
                day.IsBasalEstimated = basal.IsEstimatedWithin(day.Timestamp, day.EndTimestamp);
                day.BasalScheduleMissingHours = basal.ScheduleMissingHoursWithin(day.Timestamp, day.EndTimestamp);
                day.BasalScheduleWithheldHours = basal.ScheduleWithheldHoursWithin(day.Timestamp, day.EndTimestamp);
            }

            var recorded = card.Months.SelectMany(m => m.Days)
                .Where(d => InsulinDeliveryReader.RecordedWithin(records, basal, d.Timestamp, d.EndTimestamp))
                .ToHashSet();
            var today = LocalSlotBinning.DayStartMills(LocalSlotBinning.LocalDay(timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), timeZone), timeZone);
            foreach (var month in card.Months)
            {
                if (month.Summary is not { Tdd: not null } summary)
                    continue;
                var (from, to) = (month.Days.Min(d => d.Timestamp), Math.Min(today, month.Days.Max(d => d.EndTimestamp)));
                if (!month.Days.Any(d => d.EndTimestamp <= to && recorded.Contains(d)))
                {
                    summary.Tdd = null;
                    continue;
                }
                summary.BasalScheduleMissingHours = basal.ScheduleMissingHoursWithin(from, to);
                summary.BasalScheduleWithheldHours = basal.ScheduleWithheldHoursWithin(from, to);
            }
            WithoutTotalsOf([.. card.Months.SelectMany(m => m.Days).Where(d => !recorded.Contains(d))]);
        }
        else
        {
            WithoutTreatments(card);
        }

        if (excludedDays)
            await MarkExcludedDaysAsync(card, ct);

        return new PunchCardRead(card, glucose, insulin, carbs, basal.ScheduleRead);
    }

    private static void WithoutTreatments(PunchCardResponse card)
    {
        card.GlobalMaxCarbs = card.GlobalMaxInsulin = card.GlobalMaxCarbInsulinDiff = null;
        foreach (var month in card.Months)
        {
            month.MaxCarbs = month.MaxInsulin = month.MaxCarbInsulinDiff = null;
            if (month.Summary is { } summary)
                summary.Tdd = summary.AvgDailyCarbs = null;
            WithoutTotalsOf(month.Days);
        }
    }

    private static void WithoutTotalsOf(IEnumerable<PunchCardDay> days)
    {
        foreach (var day in days)
        {
            day.TotalCarbs = day.TotalInsulin = day.TotalBolus = day.TotalBasal = day.CarbToInsulinRatio = null;
            day.BasalScheduleMissingHours = day.BasalScheduleWithheldHours = 0;
        }
    }

    private async Task MarkExcludedDaysAsync(PunchCardResponse card, CancellationToken ct)
    {
        var empty = card.Months.SelectMany(m => m.Days).Where(d => d.TotalReadings == 0).ToList();
        if (empty.Count == 0)
            return;

        var spans = await stateSpans.GetDataExclusionsAsync(
            empty.Min(d => d.Timestamp).ToUtcDateTime(), empty.Max(d => d.EndTimestamp).ToUtcDateTime(), ct);
        var excluded = IntervalSet.Of(spans.Select(s => new MillsInterval(s.StartMills, s.EndMills ?? long.MaxValue)));
        var candidates = empty.Where(d => excluded.Overlaps(d.Timestamp, d.EndTimestamp)).ToList();
        if (candidates.Count == 0)
            return;

        var readings = await sensorGlucoseRepository.GetTrustedTimesAsync(
            candidates.Min(d => d.Timestamp).ToUtcDateTime(), (candidates.Max(d => d.EndTimestamp) - 1).ToUtcDateTime(), ct);
        var times = readings.Select(r => r.ToMills()).Order().ToList();
        foreach (var day in candidates)
        {
            var at = times.BinarySearch(day.Timestamp);
            var next = at < 0 ? ~at : at;
            day.HasOnlyExcludedReadings = next < times.Count && times[next] < day.EndTimestamp;
        }
    }
}
