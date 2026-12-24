namespace Nocturne.Core.Models;

/// <summary>
/// One day of aggregated stats for the punch-card calendar view: TIR + treatment totals + raw entries.
/// </summary>
public class PunchCardDay
{
    /// <summary>Date string in YYYY-MM-DD form.</summary>
    public string Date { get; set; } = "";

    /// <summary>Local-midnight Unix milliseconds for the day.</summary>
    public long Timestamp { get; set; }

    /// <summary>The next local midnight in Unix milliseconds: the exclusive end of the day, which is not always 24 hours after <see cref="Timestamp"/>.</summary>
    public long EndTimestamp { get; set; }

    /// <summary>Count of the day's CGM readings.</summary>
    public int TotalReadings { get; set; }

    /// <summary>
    /// The percent of the day, up to now for today, that the readings statistics keep cover: the time each reading
    /// stands for at its sensor's cadence, so a one-minute and a fifteen-minute sensor both reach 100. A gap, an invalid
    /// reading and a reading in a <see cref="StateSpanCategory.DataExclusion"/> span cover nothing. Today does not count
    /// up to an hour after its last reading, which an uploader may not have sent yet. Null when no time is left to
    /// measure, as for a day that has not started.
    /// </summary>
    public double? CoveragePercent { get; set; }

    /// <summary>
    /// The day has readings, but they cover less than <see cref="DataSufficiencyAssessment.MinimumCompleteness"/> percent
    /// of it (<see cref="CoveragePercent"/>), so its figures rest on too little data.
    /// </summary>
    public bool IsLowCoverage { get; set; }

    /// <summary>
    /// Statistics leave out every reading of the day, as <see cref="StateSpanCategory.DataExclusion"/> spans cover
    /// them: the day has no figures, but it is not a day without data. Always false for a reader without glucose access.
    /// </summary>
    public bool HasOnlyExcludedReadings { get; set; }

    public int InRangeCount { get; set; }
    public int VeryLowCount { get; set; }
    public int LowCount { get; set; }
    public int HighCount { get; set; }
    public int VeryHighCount { get; set; }

    public double InRangePercent { get; set; }

    /// <summary>Share of readings below the very-low threshold.</summary>
    public double VeryLowPercent { get; set; }

    /// <summary>Share of readings from the very-low threshold up to the low threshold.</summary>
    public double LowPercent { get; set; }

    /// <summary>Share of readings above the high threshold up to the very-high threshold.</summary>
    public double HighPercent { get; set; }

    /// <summary>Share of readings above the very-high threshold.</summary>
    public double VeryHighPercent { get; set; }

    /// <summary>Mean of every reading that day, mg/dL.</summary>
    public double AverageGlucose { get; set; }

    /// <inheritdoc cref="TimeInRangeMetrics.OutsideSensorRange"/>
    public SensorRangeShare? OutsideSensorRange { get; set; }

    /// <summary>
    /// Null, as every insulin and carb figure of the card is, when <see cref="StatisticsPart.Treatments"/> is withheld,
    /// and with the others of this day when no insulin and no carbs were recorded in it.
    /// </summary>
    public double? TotalCarbs { get; set; }
    public double? TotalInsulin { get; set; }
    public double? TotalBolus { get; set; }
    public double? TotalBasal { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.IsBasalEstimated"/>, for this day's <see cref="TotalBasal"/>.</summary>
    public bool IsBasalEstimated { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.BasalScheduleMissingHours"/>, for this day.</summary>
    public double BasalScheduleMissingHours { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.BasalScheduleWithheldHours"/>, for the same time.</summary>
    public double BasalScheduleWithheldHours { get; set; }

    /// <inheritdoc cref="TreatmentSummary.CarbToInsulinRatio"/>
    public double? CarbToInsulinRatio { get; set; }

    /// <summary>Sorted glucose readings for the day for the profile-line view.</summary>
    public List<PunchCardEntry> Entries { get; set; } = new();
}

/// <summary>One CGM reading point in the punch-card day profile.</summary>
public class PunchCardEntry
{
    public long Mills { get; set; }
    public double Mgdl { get; set; }

    /// <inheritdoc cref="GlucosePointDto.StartsRun"/>
    public bool StartsRun { get; set; }
}

/// <summary>Month-level summary aggregated across the days that had data.</summary>
public class PunchCardMonthSummary
{
    public int DayCount { get; set; }
    public int TotalReadings { get; set; }
    public double InRangePercent { get; set; }
    public double VeryLowPercent { get; set; }
    public double LowPercent { get; set; }
    public double HighPercent { get; set; }
    public double VeryHighPercent { get; set; }
    public double AvgGlucose { get; set; }

    /// <inheritdoc cref="TimeInRangeMetrics.OutsideSensorRange"/>
    public SensorRangeShare? OutsideSensorRange { get; set; }

    /// <summary>
    /// Total daily dose in units: the insulin of the calendar days the requested range covers in the month and that
    /// are over in the tenant's timezone, divided by those days, whether or not the sensor read on them. Today is in
    /// neither. Null when none of those days is over, or no insulin was recorded on them. Absent with the whole
    /// summary for a month with no readings.
    /// </summary>
    public double? Tdd { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.BasalScheduleMissingHours"/>, over the days of <see cref="Tdd"/>.</summary>
    public double BasalScheduleMissingHours { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.BasalScheduleWithheldHours"/>, for the same time.</summary>
    public double BasalScheduleWithheldHours { get; set; }

    /// <summary>
    /// Carbs per calendar day over the same days as <see cref="Tdd"/>, and null as it is.
    /// </summary>
    public double? AvgDailyCarbs { get; set; }
}

/// <summary>One month bucket within a punch-card response — days plus per-month maxes for chart scaling.</summary>
public class PunchCardMonth
{
    public int Year { get; set; }
    public int Month { get; set; }
    public string MonthName { get; set; } = "";
    public List<PunchCardDay> Days { get; set; } = new();

    public double? MaxCarbs { get; set; }
    public double? MaxInsulin { get; set; }
    public double? MaxCarbInsulinDiff { get; set; }
    public int TotalReadings { get; set; }

    /// <summary>Null until populated; null also means no days had data.</summary>
    public PunchCardMonthSummary? Summary { get; set; }
}

/// <summary>The date window covered by the response, normalised to day boundaries.</summary>
public class PunchCardDateRange
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

/// <summary>
/// Response for <c>GET /api/v4/Statistics/punch-card</c>: pre-aggregated month-by-day statistics
/// for the calendar view, computed entirely server-side without per-day round-trips.
/// </summary>
public class PunchCardResponse
{
    public List<PunchCardMonth> Months { get; set; } = new();
    public PunchCardDateRange DateRange { get; set; } = new();

    /// <summary>Maxes across all months, used by the frontend to pick consistent chart scales.</summary>
    public double? GlobalMaxCarbs { get; set; }
    public double? GlobalMaxInsulin { get; set; }
    public double? GlobalMaxCarbInsulinDiff { get; set; }

    /// <summary>As <see cref="InsulinDeliveryStatistics.IsBasalEstimated"/>, for the basal of all the days; each says it for its own (<see cref="PunchCardDay.IsBasalEstimated"/>).</summary>
    public bool IsBasalEstimated { get; set; }

    /// <summary>
    /// What the caller's access left out: without <see cref="StatisticsPart.Glucose"/> every day reads as a day with no
    /// readings, and without <see cref="StatisticsPart.Treatments"/> the insulin and carb figures are null.
    /// </summary>
    public List<StatisticsPart> WithheldParts { get; set; } = [];

    /// <summary>Why <see cref="Months"/> is empty; null when the tenant's timezone resolved.</summary>
    public TimeZoneUnavailableReason? TimeZoneUnavailableReason { get; set; }
}
