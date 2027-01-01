using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Analytics;

/// <summary>
/// Service for comprehensive glucose and treatment statistics calculations.
/// Based on International Consensus on Time in Range (2019) and subsequent updates.
/// </summary>
/// <seealso cref="GlucoseManagementIndicator"/>
/// <seealso cref="GlucoseAnalytics"/>
/// <seealso cref="SensorGlucose"/>
/// <seealso cref="GlycemicRiskIndex"/>
public interface IStatisticsService
{
    // Basic Statistics

    /// <summary>
    /// Calculate basic statistics (mean, median, standard deviation, etc.) from raw glucose values.
    /// </summary>
    /// <param name="glucoseValues">Glucose values in mg/dL.</param>
    /// <returns>A <see cref="BasicGlucoseStats"/> containing computed statistics.</returns>
    BasicGlucoseStats CalculateBasicStats(IEnumerable<double> glucoseValues);

    /// <summary>
    /// <see cref="CalculateBasicStats(IEnumerable{double})"/> of <paramref name="readings"/>, saying also when the
    /// lowest or highest of them is a stand-in (<see cref="SensorGlucose.OutsideSensorRange"/>).
    /// </summary>
    BasicGlucoseStats CalculateBasicStats(IReadOnlyCollection<SensorGlucose> readings);

    /// <summary>
    /// Calculate the arithmetic mean of a collection of values.
    /// </summary>
    /// <param name="values">Numeric values to average.</param>
    /// <returns>Arithmetic mean.</returns>
    double CalculateMean(IList<double> values);

    /// <summary>
    /// Calculate a specific percentile from pre-sorted values.
    /// </summary>
    /// <param name="sortedValues">Values sorted in ascending order.</param>
    /// <param name="percentile">Percentile to calculate (0-100).</param>
    /// <returns>The value at the requested percentile.</returns>
    double CalculatePercentile(IList<double> sortedValues, double percentile);

    /// <summary>
    /// Extract glucose values in mg/dL from <see cref="SensorGlucose"/> entries.
    /// </summary>
    /// <param name="entries"><see cref="SensorGlucose"/> entries to extract values from.</param>
    /// <returns>Glucose values in mg/dL.</returns>
    IEnumerable<double> ExtractGlucoseValues(IEnumerable<SensorGlucose> entries);

    // Modern Glycemic Indicators

    /// <summary>
    /// Calculate Glucose Management Indicator (GMI) - modern replacement for estimated A1c
    /// Formula: GMI (%) = 3.31 + (0.02392 × mean glucose in mg/dL)
    /// </summary>
    GlucoseManagementIndicator CalculateGMI(double meanGlucose);

    /// <summary>
    /// Calculate Glycemia Risk Index (GRI) - composite risk score from 0-100
    /// Formula: GRI = (3.0 × VLow%) + (2.4 × Low%) + (1.6 × VHigh%) + (0.8 × High%)
    /// </summary>
    GlycemicRiskIndex CalculateGRI(TimeInRangeMetrics timeInRange);

    /// <summary>
    /// Assess glucose data against clinical targets for a specific diabetes population
    /// </summary>
    ClinicalTargetAssessment AssessAgainstTargets(
        GlucoseAnalytics analytics,
        DiabetesPopulation population = TargetGroups.Default
    );

    /// <summary>
    /// Check if there is sufficient data for a valid clinical report
    /// Requires minimum 70% data coverage per international guidelines.
    /// Days with data are counted on <paramref name="timeZone"/>'s calendar, UTC when null.
    /// </summary>
    DataSufficiencyAssessment AssessDataSufficiency(
        IEnumerable<SensorGlucose> entries,
        int days = 14,
        int expectedReadingsPerDay = 288,
        TimeZoneInfo? timeZone = null
    );

    /// <summary>
    /// Assess the reliability of a statistics block based on data duration and reading count.
    /// Returns raw facts (days of data, reading count, recommended minimum) so the frontend
    /// can compose a plain-English reliability message. The recommended minimum follows
    /// <paramref name="windowDays"/>, the length of the requested window, up to the 14-day clinical standard.
    /// </summary>
    StatisticReliability AssessReliability(
        int daysOfData,
        int readingCount,
        int windowDays
    );

    /// <summary>
    /// Calculate extended glucose analytics including GMI, GRI, and clinical assessment.
    /// <paramref name="startDate"/> and <paramref name="endDate"/> are the window the readings were
    /// requested for: <see cref="DataQuality.CgmActivePercent"/> is measured over them, so a sensor off
    /// for part of the window scores that part as missed. A null bound is the first or last reading.
    /// </summary>
    ExtendedGlucoseAnalytics AnalyzeGlucoseDataExtended(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<Bolus> boluses,
        IEnumerable<CarbIntake> carbIntakes,
        int windowDays,
        DateTime? startDate,
        DateTime? endDate,
        DiabetesPopulation population = TargetGroups.Default,
        TimeZoneInfo? timeZone = null
    );

    /// <summary>
    /// <see cref="AnalyzeGlucoseDataExtended"/> for the figures a review states and no more: time in range (and so GRI),
    /// GMI, the mean and basic statistics, data quality, reliability, and of the variability metrics only the coefficient
    /// of variation and standard deviation. Every other field is left at its default, not computed, so a caller reads
    /// only those. Judged against the band edges of <paramref name="population"/>.
    /// </summary>
    ExtendedGlucoseAnalytics AnalyzeGlucoseFigures(
        IEnumerable<SensorGlucose> entries,
        int windowDays,
        DateTime? startDate,
        DateTime? endDate,
        DiabetesPopulation population,
        TimeZoneInfo? timeZone
    );

    // Glycemic Variability

    /// <summary>
    /// Calculate comprehensive glycemic variability metrics.
    /// </summary>
    /// <param name="values">Glucose values in mg/dL.</param>
    /// <param name="entries"><see cref="SensorGlucose"/> entries with timestamps for time-dependent metrics.</param>
    /// <param name="timeZone">Tenant zone that bounds the days of <see cref="CalculateADRR"/>.</param>
    /// <returns>
    /// A <see cref="GlycemicVariability"/> containing all variability metrics, or null for fewer
    /// than two plausible glucose values.
    /// </returns>
    GlycemicVariability? CalculateGlycemicVariability(
        IEnumerable<double> values,
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo? timeZone
    );

    /// <summary>
    /// Calculate estimated A1C from average glucose using the Nathan formula.
    /// </summary>
    /// <param name="averageGlucose">Average glucose in mg/dL.</param>
    /// <returns>Estimated A1C as a percentage.</returns>
    double CalculateEstimatedA1C(double averageGlucose);

    /// <summary>
    /// Calculate Mean Amplitude of Glycemic Excursions (MAGE).
    /// </summary>
    /// <param name="values">Glucose values in mg/dL.</param>
    /// <returns>MAGE value in mg/dL, or null for fewer than three values or when no excursion counts.</returns>
    double? CalculateMAGE(IEnumerable<double> values);

    /// <summary>
    /// Calculate Average Daily Risk Range (ADRR) over tenant-local days.
    /// </summary>
    /// <param name="entries"><see cref="SensorGlucose"/> entries with timestamps.</param>
    /// <param name="timeZone">Tenant zone the days are bounded in.</param>
    /// <returns>ADRR value, or null without a zone or when no day has a plausible reading.</returns>
    double? CalculateADRR(IEnumerable<SensorGlucose> entries, TimeZoneInfo? timeZone);

    /// <summary>
    /// Calculate the J-Index (Wojcicki 1995), combining mean and sample standard deviation.
    /// </summary>
    /// <param name="values">Glucose values in mg/dL.</param>
    /// <param name="mean">Pre-calculated mean glucose in mg/dL.</param>
    /// <returns>J-Index value.</returns>
    double CalculateJIndex(IEnumerable<double> values, double mean);

    /// <summary>
    /// Calculate High Blood Glucose Index (HBGI).
    /// </summary>
    /// <param name="values">Glucose values in mg/dL.</param>
    /// <returns>HBGI value.</returns>
    /// <exception cref="ArgumentException">Thrown when the values collection is empty.</exception>
    double CalculateHBGI(IEnumerable<double> values);

    /// <summary>
    /// Calculate Low Blood Glucose Index (LBGI).
    /// </summary>
    /// <param name="values">Glucose values in mg/dL.</param>
    /// <returns>LBGI value.</returns>
    /// <exception cref="ArgumentException">Thrown when the values collection is empty.</exception>
    double CalculateLBGI(IEnumerable<double> values);

    /// <summary>
    /// Calculate Patient Glycemic Status (PGS) composite score.
    /// </summary>
    /// <param name="timeInRangePercent">Percentage of covered time in the target range, as <see cref="CalculateTimeInRange"/> reports it.</param>
    /// <param name="gvi">Pre-calculated GVI.</param>
    /// <param name="meanGlucose">Pre-calculated mean glucose in mg/dL.</param>
    /// <returns>PGS composite score.</returns>
    double CalculatePGS(double timeInRangePercent, double gvi, double meanGlucose);

    // Time in Range

    /// <summary>
    /// Calculate Time in Range (TIR) metrics per international consensus thresholds.
    /// </summary>
    /// <param name="entries"><see cref="SensorGlucose"/> entries.</param>
    /// <param name="thresholds">Optional custom <see cref="GlycemicThresholds"/>. Uses consensus defaults if <c>null</c>.</param>
    /// <returns><see cref="TimeInRangeMetrics"/> with percentages for each range.</returns>
    TimeInRangeMetrics CalculateTimeInRange(
        IEnumerable<SensorGlucose> entries,
        GlycemicThresholds? thresholds = null
    );

    /// <summary>
    /// Calculate time below / within / above a personal target range schedule. Each reading is
    /// evaluated against the schedule entry active at that reading's local time of day in
    /// <paramref name="tenantTimeZone"/>.
    /// </summary>
    /// <param name="entries"><see cref="SensorGlucose"/> entries.</param>
    /// <param name="scheduleEntries">The tenant's target range schedule entries.</param>
    /// <param name="tenantTimeZone">The tenant's local timezone, or null when it has no usable one.</param>
    /// <returns>
    /// The three-way split, or null when there are no valid readings or no schedule entries, or when
    /// <paramref name="tenantTimeZone"/> is null and the schedule has several entries. A single-entry
    /// schedule applies at every time of day, so it needs no zone.
    /// </returns>
    PersonalRangeTimeInRange? CalculatePersonalRangeTime(
        IEnumerable<SensorGlucose> entries,
        List<TargetRangeEntry> scheduleEntries,
        TimeZoneInfo? tenantTimeZone
    );

    // Glucose Distribution

    /// <summary>
    /// Calculate glucose distribution across bins from <see cref="SensorGlucose"/> entries.
    /// </summary>
    /// <param name="entries"><see cref="SensorGlucose"/> entries.</param>
    /// <param name="bins">Optional custom distribution bins. Uses default bins if <c>null</c>.</param>
    /// <returns>Distribution data points for histogram rendering.</returns>
    IEnumerable<DistributionDataPoint> CalculateGlucoseDistribution(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<DistributionBin>? bins = null
    );

    /// <summary>
    /// Averaged statistics for each hour of the day, bucketed on the tenant's local clock rather
    /// than on each reading's own recorded offset.
    /// </summary>
    /// <param name="entries"><see cref="SensorGlucose"/> entries.</param>
    /// <param name="tenantTimeZone">
    /// The tenant's local timezone, or null when none resolves, in which case each reading is placed
    /// by its own recorded offset.
    /// </param>
    /// <param name="population">The population whose band edges each reading is classified on
    /// (<see cref="HourlyBandThresholds"/>), as the analysis it sits beside is judged.</param>
    /// <returns>All 24 hours in order, midnight first.</returns>
    IEnumerable<AveragedStats> CalculateAveragedStats(
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo? tenantTimeZone,
        DiabetesPopulation population = TargetGroups.Default
    );

    /// <summary>
    /// The band edges <see cref="CalculateAveragedStats"/> classifies each reading on for <paramref name="population"/>,
    /// and <see cref="CalculateHourlyPatterns"/> for <see cref="TargetGroups.Default"/>, as a fresh copy on every call:
    /// changing it changes nothing else.
    /// </summary>
    GlycemicThresholds HourlyBandThresholds(DiabetesPopulation population);

    /// <summary>
    /// The hourly-patterns report: each hour's statistics and split around the consensus range,
    /// with the best, worst and most-below-range hours among those with enough data to rank.
    /// </summary>
    /// <param name="entries"><see cref="SensorGlucose"/> entries.</param>
    /// <param name="tenantTimeZone">As for <see cref="CalculateAveragedStats"/>.</param>
    HourlyPatterns CalculateHourlyPatterns(
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo? tenantTimeZone
    );

    /// <summary>
    /// Mean glucose per weekday in each five-minute slot of the day, bucketed on the tenant's
    /// local clock, for the week-to-week report. Readings without a timestamp or glucose value
    /// are skipped; slots no reading falls in are absent.
    /// </summary>
    /// <param name="entries"><see cref="SensorGlucose"/> entries.</param>
    /// <param name="tenantTimeZone">The tenant's local timezone.</param>
    /// <returns>The populated slots in time-of-day order.</returns>
    IEnumerable<WeekdayGlucoseSlot> CalculateWeekdayAverages(
        IEnumerable<SensorGlucose> entries,
        TimeZoneInfo tenantTimeZone
    );

    // Treatment Statistics

    /// <summary>
    /// Calculate a treatment summary from <see cref="Bolus"/> and <see cref="CarbIntake"/> records.
    /// </summary>
    /// <param name="boluses"><see cref="Bolus"/> records.</param>
    /// <param name="carbIntakes"><see cref="CarbIntake"/> records.</param>
    /// <param name="foodsByCarbIntake">Optional food breakdown keyed by <see cref="CarbIntake"/> ID.</param>
    /// <param name="dayCount">Calendar days the records cover, for the per-day averages.</param>
    /// <param name="deliveredTempBasals">
    /// The window's delivered temp basals. The extended boluses among them pair with a meal, so
    /// <see cref="TreatmentSummary.CarbToInsulinRatio"/> pairs meals as <see cref="InsulinDeliveryStatistics.IcRatio"/> does.
    /// Null for a caller that has no temp basals: an extended bolus then leaves its meal unpaired.
    /// </param>
    /// <returns>A <see cref="TreatmentSummary"/> with insulin and carb statistics.</returns>
    TreatmentSummary CalculateTreatmentSummary(IEnumerable<Bolus> boluses, IEnumerable<CarbIntake> carbIntakes, IReadOnlyDictionary<Guid, List<TreatmentFood>>? foodsByCarbIntake = null, int dayCount = 1, DeliveredTempBasals? deliveredTempBasals = null);

    /// <summary>
    /// Calculate overall daily averages from per-day data points.
    /// </summary>
    /// <param name="dailyDataPoints">Per-day data points.</param>
    /// <returns>Overall averages, or <c>null</c> if no data.</returns>
    OverallAverages? CalculateOverallAverages(IEnumerable<DayData> dailyDataPoints);

    /// <summary>
    /// Calculate comprehensive insulin delivery statistics.
    /// Algorithm boluses count as bolus insulin. Basal data comes from TempBasals and basalInjections (MDI); pass empty collections if none are available.
    /// </summary>
    /// <param name="suspensions">See <c>StatisticsService.ClipOverlappingTempBasals</c>.</param>
    /// <param name="untilMills">Where a temp basal or suspension still running stops: now, or the window end when that comes first.</param>
    /// <param name="boluses">Manual boluses.</param>
    /// <param name="algorithmBoluses">Automatic boluses.</param>
    /// <param name="tempBasals">May hold profile basal the caller added as <see cref="TempBasalOrigin.Scheduled"/> rows.</param>
    /// <param name="carbIntakes">Carb intakes.</param>
    /// <param name="startDate">UTC.</param>
    /// <param name="endDate">UTC.</param>
    /// <param name="basalInjections">MDI basal doses.</param>
    InsulinDeliveryStatistics CalculateInsulinDeliveryStatistics(
        IEnumerable<Bolus> boluses,
        IEnumerable<Bolus> algorithmBoluses,
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        IEnumerable<CarbIntake> carbIntakes,
        DateTime startDate,
        DateTime endDate,
        long untilMills,
        IEnumerable<BasalInjection>? basalInjections = null
    );

    // Validation

    /// <summary>Validate that a <see cref="Treatment"/> has the required data for statistics.</summary>
    /// <param name="treatment"><see cref="Treatment"/> to validate.</param>
    /// <returns><c>true</c> if the treatment has valid data for statistics.</returns>
    bool ValidateTreatmentData(Treatment treatment);

    /// <summary>Filter and clean <see cref="Treatment"/> records, removing invalid entries.</summary>
    /// <param name="treatments"><see cref="Treatment"/> records to clean.</param>
    /// <returns>Cleaned treatment records.</returns>
    IEnumerable<Treatment> CleanTreatmentData(IEnumerable<Treatment> treatments);

    // Unit Conversions

    /// <summary>Convert a glucose value from mmol/L to mg/dL.</summary>
    /// <param name="mmol">Glucose value in mmol/L.</param>
    /// <returns>Glucose value in mg/dL.</returns>
    double MmolToMGDL(double mmol);

    // Comprehensive Analytics
    /// <param name="windowDays">Length of the requested window in days, which sets the reliability minimum. A caller with no window passes 14.</param>
    /// <param name="timeZone">Zone in which readings are counted into days of data. Without it, UTC.</param>
    /// <param name="deviceEvents">The period's device events, from which
    /// <see cref="DataQuality.SensorWarmups"/> counts the new sensors, recorded or inferred,
    /// one per change however many sources logged it; a transmitter and sensor insert is not one
    /// (<see cref="DeviceRenewals"/>). Without them it is null: not counted.</param>
    /// <param name="entries">Glucose readings.</param>
    /// <param name="boluses">Manual boluses.</param>
    /// <param name="carbIntakes">Carb intakes.</param>
    /// <param name="population">The target group whose range the time in range is judged by.</param>
    /// <param name="startDate">UTC; null is the first reading.</param>
    /// <param name="endDate">UTC; null is the last reading.</param>
    GlucoseAnalytics AnalyzeGlucoseData(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<Bolus> boluses,
        IEnumerable<CarbIntake> carbIntakes,
        int windowDays,
        DiabetesPopulation population,
        DateTime? startDate = null,
        DateTime? endDate = null,
        IEnumerable<DeviceEvent>? deviceEvents = null,
        TimeZoneInfo? timeZone = null
    );

    /// <summary>
    /// The share of a report period a CGM was delivering readings, from readings a canonical selection
    /// has already reduced to one stream per instant. Each reading covers the time from it to the next
    /// reading of its stream, up to one cadence: its device's catalogue cadence, or the interval its
    /// source sends at around that time where that is longer, or, for a reading no given device claims,
    /// the interval its readings show around that time. Covered time is counted once however many
    /// readings cover it. Where <paramref name="cgmDevices"/> is given the period is the union of their
    /// windows clipped to the report (sensors worn at once are one stretch of time), and only covered
    /// time inside it counts. Where no devices are given the period is the report itself, which runs
    /// from the first reading to the last where <paramref name="reportStart"/> or
    /// <paramref name="reportEnd"/> is absent. The period ends no later than now: a report that has not finished
    /// owes no readings yet for the time still to come.
    /// </summary>
    /// <returns><c>null</c> without readings, or without a period to measure them against.</returns>
    double? CalculateCgmActivePercent(
        IEnumerable<SensorGlucose> readings,
        DateTime? reportStart = null,
        DateTime? reportEnd = null,
        IReadOnlyCollection<CgmDeviceWindow>? cgmDevices = null
    );

    // Site Change Analysis

    /// <summary>
    /// Analyze glucose patterns around site changes to identify impact of site age on control
    /// </summary>
    /// <param name="entries">Glucose entries</param>
    /// <param name="deviceEvents">Device events including site changes</param>
    /// <param name="hoursBeforeChange">Hours before site change to analyze (default: 12)</param>
    /// <param name="hoursAfterChange">Hours after site change to analyze (default: 24)</param>
    /// <param name="bucketSizeMinutes">Time bucket size for averaging (default: 30)</param>
    /// <returns>Site change impact analysis with averaged glucose patterns</returns>
    SiteChangeImpactAnalysis CalculateSiteChangeImpact(
        IEnumerable<SensorGlucose> entries,
        IEnumerable<DeviceEvent> deviceEvents,
        int hoursBeforeChange = 12,
        int hoursAfterChange = 24,
        int bucketSizeMinutes = 30
    );

    /// <summary>
    /// Calculate daily basal/bolus ratio breakdown.
    /// Algorithm boluses count as bolus insulin. Basal data comes from TempBasals and basalInjections (MDI); pass empty collections if none are available.
    /// Carb intakes, when given, fill each day's <see cref="DailyBasalBolusRatioData.Carbs"/>. A day with carbs and no
    /// insulin gets a row but is not counted in <see cref="DailyBasalBolusRatioResponse.DaysWithData"/>.
    /// </summary>
    /// <param name="startDate">Start of the window; a temp basal that began before it counts from here.</param>
    /// <param name="suspensions">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="untilMills">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="boluses">Manual boluses.</param>
    /// <param name="algorithmBoluses">Automatic boluses.</param>
    /// <param name="tempBasals">May hold profile basal the caller added as <see cref="TempBasalOrigin.Scheduled"/> rows.</param>
    /// <param name="userTimeZone">The zone that buckets the days.</param>
    /// <param name="basalInjections">MDI basal doses.</param>
    /// <param name="carbIntakes">Carb intakes.</param>
    DailyBasalBolusRatioResponse CalculateDailyBasalBolusRatios(
        IEnumerable<Bolus> boluses,
        IEnumerable<Bolus> algorithmBoluses,
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        DateTime startDate,
        long untilMills,
        TimeZoneInfo userTimeZone,
        IEnumerable<BasalInjection>? basalInjections = null,
        IEnumerable<CarbIntake>? carbIntakes = null);

    /// <summary>
    /// Calculate comprehensive basal analysis statistics from TempBasals. Hourly percentiles are
    /// bucketed by <paramref name="userTimeZone"/>'s local hour-of-day (0–23) so the chart shows
    /// rates against the user's wall clock, not UTC. Null leaves them empty, since there is no local
    /// hour to bucket on. Basal injections count as scheduled basal, as in
    /// <see cref="CalculateHourlyInsulinDelivery"/>.
    /// </summary>
    /// <param name="suspensions">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="untilMills">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="tempBasals">May hold profile basal the caller added as <see cref="TempBasalOrigin.Scheduled"/> rows.</param>
    /// <param name="startDate">UTC.</param>
    /// <param name="endDate">UTC.</param>
    /// <param name="userTimeZone">The zone that buckets the hours; null leaves them empty.</param>
    /// <param name="basalInjections">MDI basal doses.</param>
    /// <param name="extendedBolusIsBasal">
    /// Counts all of an extended bolus delivered as a temp basal, and not only its basal part, which is what
    /// <see cref="CalculateInsulinDeliveryStatistics"/> counts as basal.
    /// </param>
    BasalAnalysisResponse CalculateBasalAnalysis(
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        DateTime startDate,
        DateTime endDate,
        long untilMills,
        TimeZoneInfo? userTimeZone = null,
        IEnumerable<BasalInjection>? basalInjections = null,
        bool extendedBolusIsBasal = false);

    /// <summary>
    /// Calculate the average insulin delivered per hour of day, from temp basals (with any profile
    /// fallback the caller added), basal injections and boluses. Algorithm boluses are reported as
    /// automatic bolus, not basal. Basal insulin is duration-weighted across the
    /// <paramref name="userTimeZone"/>-local hours each TempBasal overlaps, and so is the extended part of a
    /// square or dual bolus, which still counts whole on the day it starts; averages
    /// divide by the number of distinct local days that have delivery data, so a
    /// period that extends beyond the available data does not distort the pattern.
    /// Basal injections count as scheduled basal, each dose at a constant rate until the next
    /// (<c>StatisticsService.BasalInjectionPieces</c>), beside the temp basals rather than in
    /// place of them, so read them from <c>StatisticsService.BasalInjectionReadSpan</c>.
    /// <paramref name="profileBasalSegments"/> is the profile's schedule over the window; it fills
    /// <see cref="HourlyInsulinDeliveryPoint.ProfileBasalRate"/> and is left at zero when absent.
    /// </summary>
    /// <param name="suspensions">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="untilMills">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="tempBasals">May hold profile basal the caller added as <see cref="TempBasalOrigin.Scheduled"/> rows.</param>
    /// <param name="boluses">Manual boluses.</param>
    /// <param name="algorithmBoluses">Automatic boluses.</param>
    /// <param name="startDate">UTC.</param>
    /// <param name="endDate">UTC.</param>
    /// <param name="userTimeZone">The zone of the local hours and days.</param>
    /// <param name="basalInjections">MDI basal doses.</param>
    /// <param name="profileBasalSegments">Null leaves the profile rate at zero.</param>
    HourlyInsulinDeliveryResponse CalculateHourlyInsulinDelivery(
        IEnumerable<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        IEnumerable<Bolus> boluses,
        IEnumerable<Bolus> algorithmBoluses,
        DateTime startDate,
        DateTime endDate,
        long untilMills,
        TimeZoneInfo userTimeZone,
        IEnumerable<BasalInjection>? basalInjections = null,
        IEnumerable<BasalSegment>? profileBasalSegments = null);

    /// <summary>
    /// The registered CGMs among <paramref name="readingCounts"/> (readings per device, a null device
    /// for the unattributed ones), each with its reading count, then a nameless entry with no device
    /// id when any reading has no device.
    /// </summary>
    IEnumerable<ContributingDevice> CalculateContributingDevices(
        IReadOnlyCollection<(Guid? PatientDeviceId, int Count)> readingCounts,
        IEnumerable<PatientDevice> devices);

    /// <summary>
    /// One standard period of the multi-period report. Every collection is the period's slice, and
    /// <paramref name="tempBasals"/> already holds any profile basal standing in for the pump's.
    /// A period with too few readings has its counts, insulin and carbs, and no glucose figure.
    /// </summary>
    /// <param name="suspensions">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="untilMills">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="periodDays">Days in the period.</param>
    /// <param name="startDate">UTC.</param>
    /// <param name="endDate">UTC.</param>
    /// <param name="entries">Glucose readings.</param>
    /// <param name="manualBoluses">Manual boluses.</param>
    /// <param name="algorithmBoluses">Automatic boluses.</param>
    /// <param name="tempBasals">May hold profile basal the caller added as <see cref="TempBasalOrigin.Scheduled"/> rows.</param>
    /// <param name="basalInjections">MDI basal doses.</param>
    /// <param name="carbs">Carb intakes.</param>
    /// <param name="deviceEvents">Device events.</param>
    /// <param name="population">The group whose range the period's time in range is judged by.</param>
    /// <param name="timeZone">The zone the days are counted in.</param>
    PeriodStatistics CalculatePeriodStatistics(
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
        TimeZoneInfo? timeZone);

    /// <summary>
    /// Per-day glucose, treatment and basal figures for the calendar punch-card view, bucketed into
    /// the tenant's local days from <paramref name="startDate"/> to <paramref name="endDate"/> inclusive.
    /// </summary>
    /// <param name="suspensions">As for <see cref="CalculateInsulinDeliveryStatistics"/>.</param>
    /// <param name="now">Ends the window of a range that has not finished, and sets which day is today.</param>
    /// <param name="glucose">Glucose readings.</param>
    /// <param name="manualBoluses">Manual boluses.</param>
    /// <param name="algorithmBoluses">Automatic boluses.</param>
    /// <param name="carbs">Carb intakes.</param>
    /// <param name="tempBasals">May hold profile basal the caller added as <see cref="TempBasalOrigin.Scheduled"/> rows.</param>
    /// <param name="basalInjections">MDI basal doses.</param>
    /// <param name="startDate">First local day of the card.</param>
    /// <param name="endDate">Last local day of the card, inclusive.</param>
    /// <param name="timeZone">The tenant zone that bounds each day.</param>
    /// <param name="cancellationToken">Cancels the calculation.</param>
    PunchCardResponse CalculatePunchCard(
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
        CancellationToken cancellationToken = default);
}

/// <summary>
/// A registered CGM's claim on a report period, for
/// <see cref="IStatisticsService.CalculateCgmActivePercent"/>.
/// </summary>
/// <param name="DeviceId">Matched against <see cref="SensorGlucose.PatientDeviceId"/>.</param>
/// <param name="Start">When the device came into use; the report start when absent.</param>
/// <param name="End">When the device went out of use; the report end when absent.</param>
/// <param name="CadenceMinutes">
/// The cadence the catalogue publishes for the device. Its readings each stand for this, or for the usual
/// interval of a source that sends fewer of them, not for the gaps between them.
/// </param>
public sealed record CgmDeviceWindow(
    Guid DeviceId,
    DateTime? Start,
    DateTime? End,
    double? CadenceMinutes
);
