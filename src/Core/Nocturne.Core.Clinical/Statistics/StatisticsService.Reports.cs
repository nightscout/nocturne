using System.Globalization;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

public partial class StatisticsService
{
    private const int MinimumPeriodReadings = 10;

    private static readonly string[] MonthNames =
    [
        "January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December"
    ];

    /// <inheritdoc />
    public IEnumerable<ContributingDevice> CalculateContributingDevices(
        IReadOnlyCollection<(Guid? PatientDeviceId, int Count)> readingCounts,
        IEnumerable<PatientDevice> devices)
    {
        var countByDevice = new Dictionary<Guid, int>();
        var unattributedCount = 0;
        foreach (var (deviceId, count) in readingCounts)
        {
            if (deviceId is { } id)
                countByDevice[id] = countByDevice.GetValueOrDefault(id) + count;
            else
                unattributedCount += count;
        }

        foreach (var d in devices.Where(d => d.DeviceCategory == DeviceCategory.CGM))
        {
            if (!countByDevice.TryGetValue(d.Id, out var readingCount) || readingCount == 0) continue;

            yield return new ContributingDevice
            {
                PatientDeviceId = d.Id,
                Name = d.DisplayName(),
                ReadingCount = readingCount,
            };
        }

        if (unattributedCount > 0)
        {
            yield return new ContributingDevice
            {
                PatientDeviceId = null,
                Name = null,
                ReadingCount = unattributedCount,
            };
        }
    }

    /// <summary>Whether a period's readings are enough to compute its analytics.</summary>
    public static bool HasSufficientPeriodData(int entryCount) => entryCount >= MinimumPeriodReadings;

    /// <inheritdoc />
    public PeriodStatistics CalculatePeriodStatistics(
        int periodDays,
        DateTime startDate,
        DateTime endDate,
        IReadOnlyCollection<SensorGlucose> entries,
        IReadOnlyCollection<Bolus> manualBoluses,
        IReadOnlyCollection<Bolus> algorithmBoluses,
        IReadOnlyCollection<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        IReadOnlyCollection<BasalInjection> basalInjections,
        IReadOnlyCollection<CarbIntake> carbs,
        IReadOnlyCollection<DeviceEvent> deviceEvents,
        DiabetesPopulation population,
        long untilMills,
        TimeZoneInfo? timeZone)
    {
        var statistics = new PeriodStatistics
        {
            PeriodDays = periodDays,
            StartDate = startDate,
            EndDate = endDate,
            HasSufficientData = HasSufficientPeriodData(entries.Count),
            EntryCount = entries.Count,
            TreatmentCount = manualBoluses.Count + carbs.Count,
        };

        statistics.TreatmentSummary = CalculateTreatmentSummary(
            manualBoluses, carbs, dayCount: periodDays,
            deliveredTempBasals: DeliveredTempBasalsWithin(tempBasals, suspensions, startDate, untilMills));
        statistics.InsulinDelivery = CalculateInsulinDeliveryStatistics(
            manualBoluses,
            algorithmBoluses,
            tempBasals,
            suspensions,
            carbs,
            startDate,
            endDate,
            untilMills,
            basalInjections);

        if (!statistics.HasSufficientData) return statistics;

        var analytics = AnalyzeGlucoseData(
            entries,
            manualBoluses,
            carbs,
            deviceEvents: deviceEvents,
            windowDays: periodDays,
            population: population,
            timeZone: timeZone);

        statistics.Analytics = analytics;
        statistics.Reliability = analytics.Reliability;
        statistics.Gmi = CalculateGMI(analytics.BasicStats.Mean);
        statistics.Gmi.Reliability = analytics.Reliability;
        return statistics;
    }

    /// <summary>
    /// The <c>untilMills</c> of <see cref="IStatisticsService.CalculateInsulinDeliveryStatistics"/>
    /// for a window ending at <paramref name="endUtc"/>. A window that ends in the future has not
    /// delivered past <paramref name="now"/>.
    /// </summary>
    public static long UntilMills(DateTime endUtc, DateTimeOffset now) =>
        Math.Min(
            endUtc.ToMills(),
            now.ToUnixTimeMilliseconds());

    /// <summary>
    /// The UTC span of the calendar days <paramref name="startDate"/> to <paramref name="endDate"/>
    /// inclusive on the tenant's clock, ending one tick before the next local midnight.
    /// </summary>
    public static (DateTime StartUtc, DateTime EndUtc) PunchCardRange(
        DateOnly startDate, DateOnly endDate, TimeZoneInfo timeZone) =>
        (
            TimeZoneHelper.ConvertTimeToUtc(startDate.ToDateTime(TimeOnly.MinValue), timeZone),
            TimeZoneHelper.ConvertTimeToUtc(endDate.ToDateTime(TimeOnly.MinValue).AddDays(1).AddTicks(-1), timeZone)
        );

    /// <inheritdoc />
    public PunchCardResponse CalculatePunchCard(
        IEnumerable<SensorGlucose> glucose,
        IEnumerable<Bolus> manualBoluses,
        IEnumerable<Bolus> algorithmBoluses,
        IEnumerable<CarbIntake> carbs,
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        IEnumerable<BasalInjection> basalInjections,
        DateOnly startDate,
        DateOnly endDate,
        TimeZoneInfo timeZone,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var startLocalDate = startDate.ToDateTime(TimeOnly.MinValue);
        var endLocalDate = endDate.ToDateTime(TimeOnly.MinValue);
        var (startUtc, endUtc) = PunchCardRange(startDate, endDate, timeZone);
        var untilMills = UntilMills(endUtc, now);

        var manual = manualBoluses.ToList();
        var algorithm = algorithmBoluses.ToList();

        var dailyBasalBolus = CalculateDailyBasalBolusRatios(
            manual, algorithm, tempBasals, suspensions, startUtc, untilMills, timeZone, basalInjections);
        var dailyInsulin = new Dictionary<string, (double Basal, double Bolus)>(StringComparer.Ordinal);
        foreach (var d in dailyBasalBolus.DailyData)
        {
            if (!string.IsNullOrEmpty(d.Date)) dailyInsulin[d.Date] = (d.Basal, d.Bolus);
        }

        var days = new List<DateTime>();
        for (var day = startLocalDate.Date; day <= endLocalDate.Date; day = day.AddDays(1)) days.Add(day);
        var windows = days.Select(d => PunchCardDayWindow.For(d, timeZone)).ToList();
        var glucoseByDay = PunchCardDayBuckets.Bucket(glucose, windows, e => e.Mills);
        var bolusesByDay = PunchCardDayBuckets.Bucket(manual, windows, b => b.Mills);
        var carbsByDay = PunchCardDayBuckets.Bucket(carbs, windows, c => c.Mills);
        var tempBasalsByDay = PunchCardDayBuckets.Bucket(
            DeliveredWithin(tempBasals, suspensions, startUtc, untilMills), windows, tb => tb.RecordStartMills);

        var monthsMap = new Dictionary<string, PunchCardMonth>(StringComparer.Ordinal);
        var coveredMinutesByDate = new Dictionary<string, double>(StringComparer.Ordinal);
        for (var i = 0; i < days.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var day = days[i];

            var monthKey = $"{day.Year}-{day.Month - 1}";
            if (!monthsMap.TryGetValue(monthKey, out var monthBucket))
            {
                monthBucket = new PunchCardMonth
                {
                    Year = day.Year,
                    Month = day.Month - 1,
                    MonthName = MonthNames[day.Month - 1],
                };
                monthsMap[monthKey] = monthBucket;
            }

            var (dayStats, coveredMinutes) = PunchCardDayStatistics(
                day,
                windows[i],
                glucoseByDay[i],
                bolusesByDay[i],
                carbsByDay[i],
                new DeliveredTempBasals(tempBasalsByDay[i], windows[i].StartMs),
                dailyInsulin,
                untilMills);

            monthBucket.Days.Add(dayStats);
            coveredMinutesByDate[dayStats.Date] = coveredMinutes;
            monthBucket.MaxCarbs = Math.Max(monthBucket.MaxCarbs ?? 0, dayStats.TotalCarbs ?? 0);
            monthBucket.MaxInsulin = Math.Max(monthBucket.MaxInsulin ?? 0, dayStats.TotalInsulin ?? 0);
            monthBucket.MaxCarbInsulinDiff = Math.Max(
                monthBucket.MaxCarbInsulinDiff ?? 0, Math.Abs(dayStats.CarbToInsulinRatio ?? 0));
            monthBucket.TotalReadings += dayStats.TotalReadings;
        }

        var today = LocalSlotBinning.LocalDay(now.ToUnixTimeMilliseconds(), timeZone);
        foreach (var month in monthsMap.Values)
            month.Summary = SummariseMonth(month, today, coveredMinutesByDate);

        var months = monthsMap.Values
            .OrderBy(m => m.Year).ThenBy(m => m.Month)
            .ToList();

        return new PunchCardResponse
        {
            Months = months,
            DateRange = new PunchCardDateRange
            {
                From = startUtc.ToString("o", CultureInfo.InvariantCulture),
                To = endUtc.ToString("o", CultureInfo.InvariantCulture),
            },
            GlobalMaxCarbs = months.Count > 0 ? months.Max(m => m.MaxCarbs) : 0,
            GlobalMaxInsulin = months.Count > 0 ? months.Max(m => m.MaxInsulin) : 0,
            GlobalMaxCarbInsulinDiff = months.Count > 0 ? months.Max(m => m.MaxCarbInsulinDiff) : 0,
        };
    }

    private (PunchCardDay Day, double CoveredMinutes) PunchCardDayStatistics(
        DateTime day,
        PunchCardDayWindow window,
        IReadOnlyList<SensorGlucose> dayEntries,
        IReadOnlyList<Bolus> dayBoluses,
        IReadOnlyList<CarbIntake> dayCarbs,
        DeliveredTempBasals dayTempBasals,
        IReadOnlyDictionary<string, (double Basal, double Bolus)> dailyInsulin,
        long untilMills)
    {
        TimeInRangeMetrics? tir = null;
        double coveredMinutes = 0;
        if (dayEntries.Count > 0)
            (tir, coveredMinutes) = TimeInRangeOverCoverage(dayEntries);
        TreatmentSummary? treatment = dayBoluses.Count > 0 || dayCarbs.Count > 0
            ? CalculateTreatmentSummary(dayBoluses, dayCarbs, deliveredTempBasals: dayTempBasals)
            : null;

        var pct = tir?.Percentages;
        var inRangePct = pct?.Target ?? 0;
        var veryLowPct = pct?.VeryLow ?? 0;
        var lowPct = pct?.Low ?? 0;
        var highPct = pct?.High ?? 0;
        var veryHighPct = pct?.VeryHigh ?? 0;

        var dateStr = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var totals = treatment?.Totals;
        var (totalBasal, totalBolus) = dailyInsulin.GetValueOrDefault(dateStr);

        var plausible = dayEntries
            .Where(e => GlucoseStatistics.IsPlausibleReading(e.Mgdl))
            .OrderBy(e => e.Mills)
            .ToList();
        var starts = GlucoseGaps.Mark(plausible).Starts;
        var entries = plausible
            .Select((e, i) => new PunchCardEntry { Mills = e.Mills, Mgdl = e.Mgdl, StartsRun = starts[i] })
            .ToList();

        var totalReadings = entries.Count;
        var coverage = CoveragePercent(window, untilMills, coveredMinutes, entries.Count > 0 ? entries[^1].Mills : null);

        var punchCardDay = new PunchCardDay
        {
            Date = dateStr,
            Timestamp = window.StartMs,
            EndTimestamp = window.EndMs + 1,
            TotalReadings = totalReadings,
            CoveragePercent = coverage,
            IsLowCoverage = totalReadings > 0 && coverage < DataSufficiencyAssessment.MinimumCompleteness,
            InRangeCount = ReadingsAt(inRangePct, totalReadings),
            VeryLowCount = ReadingsAt(veryLowPct, totalReadings),
            LowCount = ReadingsAt(lowPct, totalReadings),
            HighCount = ReadingsAt(highPct, totalReadings),
            VeryHighCount = ReadingsAt(veryHighPct, totalReadings),
            InRangePercent = inRangePct,
            VeryLowPercent = veryLowPct,
            LowPercent = lowPct,
            HighPercent = highPct,
            VeryHighPercent = veryHighPct,
            AverageGlucose = totalReadings > 0 ? entries.Average(e => e.Mgdl) : 0,
            OutsideSensorRange = tir?.OutsideSensorRange,
            TotalCarbs = totals?.Food?.Carbs ?? 0,
            TotalInsulin = totalBolus + totalBasal,
            TotalBolus = totalBolus,
            TotalBasal = totalBasal,
            CarbToInsulinRatio = treatment?.CarbToInsulinRatio,
            Entries = entries,
        };

        return (punchCardDay, coveredMinutes);
    }

    /// <summary>
    /// The trailing time without a reading that the day in progress does not count against itself: an uploader that
    /// syncs hourly has not sent it yet.
    /// </summary>
    private const long UploadGraceMills = 60 * 60_000;

    /// <summary>
    /// <paramref name="coveredMinutes"/> as a percent of the day's minutes up to <paramref name="untilMills"/>, less up
    /// to <see cref="UploadGraceMills"/> after the last reading while the day is in progress; null when no time is left
    /// to measure. A last reading's credit can run past that end, so it is capped at 100.
    /// </summary>
    private static double? CoveragePercent(
        PunchCardDayWindow window, long untilMills, double coveredMinutes, long? lastReadingMills)
    {
        var endMills = Math.Min(window.EndMs + 1, untilMills);
        // A range ends at its last day's last tick, so a day is over once untilMills reaches it.
        if (untilMills < window.EndMs && lastReadingMills is { } last)
            endMills -= Math.Clamp(endMills - last, 0, UploadGraceMills);
        var elapsedMills = endMills - window.StartMs;
        if (elapsedMills <= 0) return null;
        return ScaledRounding.Round(Math.Min(100, coveredMinutes * 60_000 / elapsedMills * 100), 1);
    }

    private static int ReadingsAt(double percent, int totalReadings) =>
        (int)Math.Round(percent / 100.0 * totalReadings);

    /// <summary>
    /// The month's zone shares are the days' shares weighted by the minutes each day's readings
    /// cover, so they equal zone minutes over covered minutes across the month whatever cadence
    /// each day was recorded at. Average glucose is by reading, as it is per day.
    /// </summary>
    private static PunchCardMonthSummary? SummariseMonth(
        PunchCardMonth month,
        DateOnly today,
        IReadOnlyDictionary<string, double> coveredMinutesByDate)
    {
        var daysWithData = month.Days.Where(d => d.TotalReadings > 0).ToList();
        if (daysWithData.Count == 0) return null;

        var totalReadings = daysWithData.Sum(d => d.TotalReadings);
        var coveredMinutes = daysWithData.Sum(d => coveredMinutesByDate.GetValueOrDefault(d.Date));

        double Share(Func<PunchCardDay, double> dayPercent) =>
            GlucoseCadence.PercentOfCovered(
                daysWithData.Sum(d => dayPercent(d) / 100 * coveredMinutesByDate.GetValueOrDefault(d.Date)),
                coveredMinutes);

        double? DailyAverage(Func<PunchCardDay, double> dayTotal) =>
            CompleteDayAverage(
                month.Days.Select(d => (DateOnly.ParseExact(d.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture), dayTotal(d))),
                today);

        return new PunchCardMonthSummary
        {
            DayCount = daysWithData.Count,
            TotalReadings = totalReadings,
            InRangePercent = Share(d => d.InRangePercent),
            VeryLowPercent = Share(d => d.VeryLowPercent),
            LowPercent = Share(d => d.LowPercent),
            HighPercent = Share(d => d.HighPercent),
            VeryHighPercent = Share(d => d.VeryHighPercent),
            AvgGlucose = daysWithData.Sum(d => d.AverageGlucose * d.TotalReadings) / totalReadings,
            OutsideSensorRange = daysWithData.Any(d => d.OutsideSensorRange is not null)
                ? new SensorRangeShare(
                    Share(d => d.OutsideSensorRange?.BelowPercent ?? 0),
                    Share(d => d.OutsideSensorRange?.AbovePercent ?? 0))
                : null,
            Tdd = DailyAverage(d => d.TotalInsulin ?? 0),
            AvgDailyCarbs = DailyAverage(d => d.TotalCarbs ?? 0),
        };
    }
}
