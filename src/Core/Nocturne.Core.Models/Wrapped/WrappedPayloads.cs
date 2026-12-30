using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Wrapped;

// Units and indexes as stated at the top of WrappedStory.cs.

/// <param name="Chapters">The chapters the story runs through after the cover, in order.</param>
public sealed record WrappedCoverPayload(IReadOnlyList<WrappedChapter> Chapters);

/// <summary>A single count: readings, full days or compression lows.</summary>
public sealed record WrappedCountPayload(int Count);

public sealed record WrappedKitPayload(int Sensors, int Sites);

/// <param name="Doses">Manual boluses.</param>
/// <param name="Meals">Carb entries, those at one instant one meal.</param>
public sealed record WrappedDecisionsPayload(int Doses, int Meals);

/// <param name="Changes">Temp basals the algorithm set and boluses it gave.</param>
/// <param name="Unannounced">Rises no carb entry announced that the loop answered.</param>
public sealed record WrappedLoopPayload(int Changes, int Unannounced);

/// <param name="NightLoopPercent">The loop's share of the insulin from 00:00 to 06:00.</param>
/// <param name="DayYouPercent">The person's share of the insulin from 08:00 to 21:00.</param>
/// <param name="HourlyLoopShare">24 entries, whole percents, null for an hour with no insulin.</param>
public sealed record WrappedSharedWorkPayload(double NightLoopPercent, double DayYouPercent, IReadOnlyList<double?> HourlyLoopShare);

/// <param name="OutsideSensorRange">The side of the sensor's range the reading was past, so the value is a stand-in; null when it was measured.</param>
public sealed record WrappedGlucosePoint(double Mgdl, int Minute, SensorRangeSide? OutsideSensorRange = null);

/// <param name="Trace">288 samples.</param>
public sealed record WrappedBestDayPayload(
    DateOnly Date, int Day, int TirPercent, IReadOnlyList<double?> Trace, WrappedGlucosePoint Low, WrappedGlucosePoint High);

/// <param name="Hours">Whole hours, rounded down.</param>
/// <param name="Start">Local time of the run's first in-range sample.</param>
/// <param name="End">Local time five minutes after the run's last sample.</param>
/// <param name="FirstDay">The day <paramref name="Trace"/> starts on.</param>
/// <param name="Trace">The whole local days the run spans, 288 samples each.</param>
/// <param name="RunFrom">Index in <paramref name="Trace"/> of the run's first sample.</param>
/// <param name="RunTo">Index in <paramref name="Trace"/> of the run's last sample, inclusive.</param>
public sealed record WrappedLongestRunPayload(
    int Hours, DateTime Start, DateTime End, int FirstDay, IReadOnlyList<double?> Trace, int RunFrom, int RunTo);

/// <param name="Month">1 to 12.</param>
/// <param name="MonthTir">12 entries, January first, null for a month without enough data.</param>
public sealed record WrappedBestMonthPayload(int Month, int TirPercent, IReadOnlyList<int?> MonthTir);

/// <param name="Hour">0 to 23, a waking hour (06:00 to 21:59).</param>
public sealed record WrappedGoldenHourPayload(int Hour, int TirPercent);

/// <param name="Weekday">ISO weekday, 1 (Monday) to 7.</param>
/// <param name="WeekdayTir">7 entries, Monday first.</param>
public sealed record WrappedWeekdayPayload(int Weekday, int TirPercent, IReadOnlyList<int> WeekdayTir);

/// <param name="Trace">288 samples of the day closest to the year's median daily profile.</param>
public sealed record WrappedTypicalDayPayload(DateOnly Date, int Day, IReadOnlyList<double?> Trace);

/// <param name="Value">In the unit <see cref="WrappedTraitId"/> states for <paramref name="Id"/>.</param>
public sealed record WrappedTrait(WrappedTraitId Id, double Value);

/// <param name="Traits">Up to three.</param>
public sealed record WrappedArchetypePayload(WrappedArchetype Archetype, IReadOnlyList<WrappedTrait> Traits);

/// <param name="Percent">Of the meals with readings over at least 80% of the three hours, to 0.1.</param>
/// <param name="Curves">Up to 12 meals, 37 points each from the meal to three hours after, mg/dL.</param>
public sealed record WrappedSteadyMealsPayload(int Count, double Percent, IReadOnlyList<IReadOnlyList<double?>> Curves);

/// <param name="Percent">Of the meals with a manual bolus, to 0.1.</param>
/// <param name="LeadMinutes">One per pre-bolused meal, in time order, at most 400.</param>
public sealed record WrappedPreBolusPayload(int Count, double Percent, int TypicalMinutes, IReadOnlyList<int> LeadMinutes);

/// <param name="Count">Meals followed by a walk.</param>
/// <param name="Percent">Of the meals on a day with steps, to 0.1.</param>
/// <param name="WithWalk">37 points, mg/dL.</param>
/// <param name="Without">37 points, mg/dL.</param>
public sealed record WrappedWalksPayload(
    int Count, double Percent, double SmallerRiseMgdl, IReadOnlyList<double?> WithWalk, IReadOnlyList<double?> Without);

/// <param name="Value">Displayed.</param>
/// <param name="HistogramFrom">
/// Displayed value of the first of <paramref name="Counts"/>: 2.2 mmol/L or 40 mg/dL, or <paramref name="Value"/> when lower.
/// </param>
/// <param name="HistogramStep">0.1 in mmol/L, 1 in mg/dL.</param>
/// <param name="Counts">
/// Readings that showed each displayed value up to 16.6 mmol/L or 300 mg/dL, or to <paramref name="Value"/> when higher,
/// every reading of the year. The slide's scale is <paramref name="HistogramFrom"/>, <paramref name="HistogramStep"/>
/// and the count of these, so it always holds the favourite.
/// </param>
public sealed record WrappedFavouritePayload(double Value, int Times, double HistogramFrom, double HistogramStep, IReadOnlyList<int> Counts);

/// <param name="Value">Displayed: the one in-range value no reading showed.</param>
/// <param name="Of">62 in mmol/L, 111 in mg/dL.</param>
/// <param name="HistogramFrom">Displayed value of the first of <paramref name="Counts"/>: 3.9 mmol/L or 70 mg/dL.</param>
/// <param name="HistogramStep">0.1 in mmol/L, 1 in mg/dL.</param>
/// <param name="Counts">Readings that showed each in-range displayed value, every reading of the year; only <paramref name="Value"/>'s is 0.</param>
public sealed record WrappedNeverSeenPayload(
    double Value, int Seen, int Of, double HistogramFrom, double HistogramStep, IReadOnlyList<int> Counts);

/// <param name="Values">Displayed, ascending.</param>
/// <param name="ValueCounts">Aligned with <paramref name="Values"/>.</param>
/// <param name="HistogramFrom">Displayed value of the first of <paramref name="Counts"/>: 54 mg/dL, or 3.0 mmol/L or the lowest of <paramref name="Values"/> below it.</param>
/// <param name="HistogramStep">0.1 in mmol/L, 1 in mg/dL.</param>
/// <param name="Counts">Readings that showed each displayed value up to 11.0 mmol/L or 200 mg/dL, every reading of the year.</param>
/// <param name="Labels">The five most shown, ascending.</param>
public sealed record WrappedRepeatedDigitsPayload(
    IReadOnlyList<double> Values,
    IReadOnlyList<int> ValueCounts,
    IReadOnlyList<double> Labels,
    int Times,
    double HistogramFrom,
    double HistogramStep,
    IReadOnlyList<int> Counts);

/// <param name="Value">Displayed.</param>
public sealed record WrappedDayValue(int Day, double Value);

/// <param name="Count">Days on which a reading showed the date as day.month.</param>
public sealed record WrappedDateMatchPayload(int Count, IReadOnlyList<int> Days, WrappedDayValue Example);

/// <param name="Value">Displayed.</param>
public sealed record WrappedClockReading(int Day, int Minute, double Value);

/// <param name="Matches">At most 400, spread over the year.</param>
public sealed record WrappedClockMatchPayload(int Count, IReadOnlyList<WrappedClockReading> Matches, WrappedClockReading Example);

public sealed record WrappedNoonMidnightPair(int Day, double MidnightMgdl, double NoonMgdl);

/// <param name="Pairs">Every day with a reading at both times.</param>
public sealed record WrappedNoonMidnightPayload(int Count, IReadOnlyList<WrappedNoonMidnightPair> Pairs, IReadOnlyList<int> MatchedDays);

/// <param name="Value">Displayed.</param>
/// <param name="Length">Readings in the run, five or more.</param>
public sealed record WrappedSameValueRun(int Day, int Minute, double Value, int Length);

/// <param name="Example">The longest run.</param>
public sealed record WrappedFiveInARowPayload(int Count, IReadOnlyList<WrappedSameValueRun> Runs, WrappedSameValueRun Example);

/// <param name="Nth">100,000, 50,000 or 25,000.</param>
/// <param name="At">Local time of that reading.</param>
public sealed record WrappedMilestonePayload(int Nth, DateTime At, double Mgdl, SensorRangeSide? OutsideSensorRange = null);

public sealed record WrappedFlattestHourPayload(DateOnly Date, int Day, int StartMinute, double MovedMgdl, IReadOnlyList<double?> Trace);

/// <param name="Amounts">Whole grams in time order, at most 1,500.</param>
/// <param name="Total">The entries <paramref name="Amounts"/> was thinned from.</param>
public sealed record WrappedCarbNumberPayload(double Grams, int Times, IReadOnlyList<double> Amounts, int Total);

/// <param name="Sizes">Units to 0.05 in time order, at most 1,500.</param>
/// <param name="Total">The manual boluses <paramref name="Sizes"/> was thinned from.</param>
public sealed record WrappedSignatureBolusPayload(double Units, int Times, IReadOnlyList<double> Sizes, int Total);

/// <param name="Units">All insulin delivered, whole units.</param>
/// <param name="Millilitres">At U-100, to 0.1.</param>
public sealed record WrappedTeacupPayload(double Units, double Millilitres);

/// <param name="Metres">The readings stacked as 1 mm sheets, to 0.1.</param>
/// <param name="Landmark">The tallest landmark of the catalogue the stack reaches.</param>
public sealed record WrappedTowerPayload(int Readings, double Metres, WrappedLandmark Landmark, double LandmarkMetres);

/// <param name="Km">At 0.75 m a step, whole kilometres.</param>
/// <param name="Route">The longest route of the person's region the steps cover.</param>
/// <param name="Daily">One per day of the window, null for a day with no step record.</param>
public sealed record WrappedStepsPayload(long Total, int Km, WrappedRoute Route, int RouteKm, IReadOnlyList<int?> Daily);

/// <param name="OffsetMinutes">The zone's offset from UTC on the first day the person was in it.</param>
public sealed record WrappedZone(string Zone, int OffsetMinutes);

/// <param name="FromDay">First day in the zone.</param>
/// <param name="ToDay">Last day in the zone, inclusive.</param>
public sealed record WrappedTrip(string Zone, int FromDay, int ToDay);

/// <param name="Home">The zone of the most days.</param>
/// <param name="Zones">Every zone, by offset, east last.</param>
/// <param name="Trips">Each stay away from <paramref name="Home"/>, in order.</param>
public sealed record WrappedTimeZonesPayload(int Count, string Home, IReadOnlyList<WrappedZone> Zones, IReadOnlyList<WrappedTrip> Trips);

/// <param name="Total">Beats: the sum over every minute with a heart rate of its beats a minute.</param>
/// <param name="PerReading">Beats for each glucose reading.</param>
public sealed record WrappedHeartbeatsPayload(long Total, int PerReading);

/// <param name="Trace">108 samples, 22:00 to 07:00.</param>
public sealed record WrappedBestNightPayload(DateOnly Date, int Day, int TirPercent, IReadOnlyList<double?> Trace);

/// <param name="Hour">The calmest hour, inside the typical sleep window.</param>
public sealed record WrappedSleptSteadyPayload(int Hour, int AsleepFromMinute, int AsleepToMinute);

/// <param name="Minute">Minutes after 22:00.</param>
/// <param name="Up">More insulin.</param>
public sealed record WrappedNightChange(int Minute, bool Up);

/// <param name="Date">The evening the night starts on.</param>
/// <param name="Trace">108 samples from 22:00.</param>
/// <param name="WakeMgdl">The reading nearest 07:00.</param>
public sealed record WrappedBusyNightPayload(DateOnly Date, IReadOnlyList<double?> Trace, IReadOnlyList<WrappedNightChange> Changes, double WakeMgdl);

/// <param name="From">The first 90 days with data: a whole percent, or GMI to 0.1.</param>
/// <param name="To">The last 90 days with data.</param>
public sealed record WrappedGrowthPayload(WrappedGrowthFigure Figure, double From, double To, WrappedDirection Better);

/// <param name="Recoveries">Minutes back to 70 mg/dL, in time order, at most 400.</param>
public sealed record WrappedComingBackPayload(int Lows, int MedianMinutes, IReadOnlyList<int> Recoveries);

/// <param name="Name">As the app shows the member.</param>
public sealed record WrappedPerson(string Name);

/// <param name="Times">Alerts this person acknowledged first.</param>
/// <param name="MedianSeconds">Median seconds from the alert to their acknowledgement.</param>
public sealed record WrappedAlertHero(string Name, int Times, int MedianSeconds);

/// <param name="People">Members with access other than the owners, at most 8.</param>
/// <param name="Total">All the members <paramref name="People"/> names the first of.</param>
/// <param name="Alerts">Alerts acknowledged in the window.</param>
/// <param name="Hero">The person who acknowledged the most alerts; null when no acknowledgement names a member.</param>
public sealed record WrappedCrewPayload(IReadOnlyList<WrappedPerson> People, int Total, int Alerts, WrappedAlertHero? Hero);

/// <param name="Name">The product name.</param>
public sealed record WrappedDevice(string Name, WrappedDeviceKind Kind);

/// <param name="Devices">CGM first, then pumps, AID apps and others.</param>
/// <param name="Since">The local date of the first glucose reading Nocturne holds.</param>
public sealed record WrappedLineupPayload(IReadOnlyList<WrappedDevice> Devices, DateOnly? Since);

/// <param name="TirPercent">Whole percent over the window.</param>
/// <param name="Headlines">The story's leading slides after the core ones, up to three, for the summary card.</param>
public sealed record WrappedCodaPayload(WrappedArchetype? Archetype, int TirPercent, int Readings, IReadOnlyList<WrappedSlideKind> Headlines);
