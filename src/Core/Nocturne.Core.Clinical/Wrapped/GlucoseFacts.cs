using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

// Glucose values are mg/dL unless named "displayed": those are in the person's unit, mmol/L to
// 0.1 or whole mg/dL. Traces are five-minute wall-clock samples in mg/dL to 0.1, null for gaps.
// "Day" is the 0-based day index in the window; "minute" is the local minute of the day.

/// <summary>Every Wrapped glucose fact of one window. A null fact means the person does not qualify.</summary>
public sealed record WrappedGlucoseFacts(
    ReadingsFact Readings,
    BestDayFact? BestDay,
    LongestRunFact? LongestRun,
    FullDaysFact? FullDays,
    BestMonthFact? BestMonth,
    GoldenHourFact? GoldenHour,
    WeekdayFact? Weekday,
    TypicalDayFact? TypicalDay,
    FavouriteFact? Favourite,
    NeverSeenFact? NeverSeen,
    RepeatedDigitsFact? RepeatedDigits,
    DateMatchFact? DateMatch,
    ClockMatchFact? ClockMatch,
    NoonMidnightFact? NoonMidnight,
    FiveInARowFact? FiveInARow,
    MilestoneFact? Milestone,
    FlattestHourFact? FlattestHour,
    BestNightFact? BestNight,
    SleptSteadyFact? SleptSteady,
    IReadOnlyList<GrowthFact> Growth,
    ComingBackFact? ComingBack,
    IReadOnlyList<GlucoseDot> Dots,
    IReadOnlyList<GlucoseDayRow> Days,
    GlucoseYearSummary? Summary,
    IReadOnlyList<double?> HourSpreadMgdl,
    GlucoseHistogram FavouriteHistogram,
    GlucoseHistogram RepeatedDigitsHistogram,
    GlucoseHistogram InRangeHistogram);

/// <summary>
/// How many of the window's readings showed each displayed value, from <paramref name="From"/> upwards in steps of
/// <paramref name="Step"/>: every reading, not a sample.
/// </summary>
/// <param name="From">The displayed value of the first bin.</param>
/// <param name="Step">0.1 in mmol/L, 1 in mg/dL.</param>
public sealed record GlucoseHistogram(double From, double Step, IReadOnlyList<int> Counts);

public sealed record ReadingsFact(int Count);

/// <param name="OutsideSensorRange">See <see cref="SensorGlucose.OutsideSensorRange"/>.</param>
public sealed record GlucosePoint(double Mgdl, int Minute, SensorRangeSide? OutsideSensorRange = null);

public sealed record BestDayFact(
    DateOnly Date,
    int Day,
    int TirPercent,
    IReadOnlyList<double?> Trace,
    GlucosePoint Low,
    GlucosePoint High);

/// <param name="Hours">Whole hours, rounded down.</param>
/// <param name="Start">Local time of the run's first in-range sample.</param>
/// <param name="End">Local time the run's last sample ends, five minutes after it starts.</param>
/// <param name="Trace">The whole local days the run spans, 288 samples each, first day first.</param>
/// <param name="RunFrom">Index in <paramref name="Trace"/> of the run's first sample.</param>
/// <param name="RunTo">Index in <paramref name="Trace"/> of the run's last sample, inclusive.</param>
public sealed record LongestRunFact(
    int Hours,
    DateTime Start,
    DateTime End,
    int FirstDay,
    IReadOnlyList<double?> Trace,
    int RunFrom,
    int RunTo);

public sealed record FullDaysFact(int Count);

/// <param name="Month">1 to 12.</param>
/// <param name="MonthTir">Twelve entries, January first; null for a month without enough data.</param>
public sealed record BestMonthFact(int Month, int TirPercent, IReadOnlyList<int?> MonthTir);

/// <param name="Hour">0 to 23, a waking hour.</param>
public sealed record GoldenHourFact(int Hour, int TirPercent);

/// <param name="Weekday">ISO weekday, 1 (Monday) to 7 (Sunday).</param>
/// <param name="WeekdayTir">Seven entries, Monday first.</param>
public sealed record WeekdayFact(int Weekday, int TirPercent, IReadOnlyList<int> WeekdayTir);

public sealed record TypicalDayFact(DateOnly Date, int Day, IReadOnlyList<double?> Trace);

/// <param name="Value">Displayed value.</param>
public sealed record FavouriteFact(double Value, int Times);

/// <param name="Value">The one in-range displayed value no reading showed.</param>
/// <param name="Seen">How many of the in-range displayed values readings showed.</param>
/// <param name="Of">How many in-range displayed values there are: 62 in mmol/L, 111 in mg/dL.</param>
public sealed record NeverSeenFact(double Value, int Seen, int Of);

/// <param name="Values">Displayed values of the kind seen at least once, ascending.</param>
/// <param name="Counts">How many readings showed each of <paramref name="Values"/>.</param>
/// <param name="Labels">The most shown of <paramref name="Values"/>, ascending.</param>
/// <param name="Times">How many readings showed any of them.</param>
public sealed record RepeatedDigitsFact(
    IReadOnlyList<double> Values,
    IReadOnlyList<int> Counts,
    IReadOnlyList<double> Labels,
    int Times);

/// <param name="Count">Days on which a reading showed the date.</param>
/// <param name="Days">Those days.</param>
public sealed record DateMatchFact(int Count, IReadOnlyList<int> Days, DayValue Example);

/// <param name="Value">Displayed value.</param>
public sealed record DayValue(int Day, double Value);

/// <param name="Value">Displayed value.</param>
public sealed record ClockMatchReading(int Day, int Minute, double Value);

/// <param name="Count">Readings that showed the time they were taken at.</param>
/// <param name="Matches">Those readings, at most <see cref="GlucoseCoincidenceFacts.MaxListed"/>, spread over the year.</param>
public sealed record ClockMatchFact(int Count, IReadOnlyList<ClockMatchReading> Matches, ClockMatchReading Example);

public sealed record NoonMidnightPair(int Day, double MidnightMgdl, double NoonMgdl);

/// <param name="Count">Days whose midnight and noon readings showed the same value.</param>
/// <param name="Pairs">Every day with a reading at both times.</param>
public sealed record NoonMidnightFact(int Count, IReadOnlyList<NoonMidnightPair> Pairs, IReadOnlyList<int> MatchedDays);

/// <param name="Minute">Local minute of the run's first reading.</param>
/// <param name="Value">Displayed value.</param>
/// <param name="Length">Readings in the run, five or more.</param>
public sealed record SameValueRun(int Day, int Minute, double Value, int Length);

/// <param name="Example">The longest run, the earliest of equals.</param>
public sealed record FiveInARowFact(int Count, IReadOnlyList<SameValueRun> Runs, SameValueRun Example);

/// <param name="Nth">100,000, 50,000 or 25,000.</param>
/// <param name="At">Local time of that reading.</param>
public sealed record MilestoneFact(int Nth, DateTime At, double Mgdl, SensorRangeSide? OutsideSensorRange = null);

public sealed record FlattestHourFact(
    DateOnly Date,
    int Day,
    int StartMinute,
    double MovedMgdl,
    IReadOnlyList<double?> Trace);

/// <param name="Date">The date the night starts on, at 22:00.</param>
/// <param name="Trace">108 samples, 22:00 to 07:00.</param>
public sealed record BestNightFact(DateOnly Date, int Day, int TirPercent, IReadOnlyList<double?> Trace);

/// <param name="Hour">The calmest hour of the day, 0 to 23, inside the sleep window.</param>
public sealed record SleptSteadyFact(int Hour, int AsleepFromMinute, int AsleepToMinute);

public enum GrowthFigure
{
    TimeInRange,
    TimeAbove,
    TimeVeryHigh,
    TimeBelow,
    Gmi,
    Cv,
}

public enum GrowthDirection
{
    Up,
    Down,
}

/// <param name="From">The first 90 days with data: a whole percent, or GMI to 0.1.</param>
/// <param name="To">The last 90 days with data, rounded the same way.</param>
public sealed record GrowthFact(GrowthFigure Figure, double From, double To, GrowthDirection Better);

/// <param name="Lows">Low episodes in the window.</param>
/// <param name="MedianMinutes">Median of every recovery, not only the listed ones.</param>
/// <param name="Recoveries">Minutes from a low's start to the first reading back at or above 70 mg/dL, in time order, at most 400.</param>
public sealed record ComingBackFact(int Lows, int MedianMinutes, IReadOnlyList<int> Recoveries);

public sealed record GlucoseDot(int Day, int Minute, double Mgdl);

/// <param name="TirPercent">Null for a day with readings over less than half of it.</param>
/// <param name="Full">Every sample in range over at least 90% of the day.</param>
/// <param name="Coverage">Share of the day's five-minute samples with a value, 0 to 1, to 0.01.</param>
public sealed record GlucoseDayRow(int Day, DateOnly Date, int? TirPercent, bool Full, double Coverage);

/// <summary>Whole-window figures the archetype is scored from. Percentages are unrounded, 0 to 100.</summary>
/// <param name="NightTirPercent">00:00 to 06:00. Null without readings then.</param>
/// <param name="MorningTirPercent">06:00 to 10:00.</param>
/// <param name="WeekendTirPercent">Saturdays and Sundays.</param>
/// <param name="WeekdayTirPercent">Mondays to Fridays.</param>
/// <param name="Nights">Nights (22:00 to 07:00) with readings over at least 90% of them.</param>
/// <param name="NightsInRange">Of those, nights every sample of which was in range.</param>
/// <param name="CalmestHour">The hour with the smallest typical spread, or null.</param>
public sealed record GlucoseYearSummary(
    double TirPercent,
    double? NightTirPercent,
    double? MorningTirPercent,
    double? WeekendTirPercent,
    double? WeekdayTirPercent,
    double CvPercent,
    double MeanMgdl,
    double GmiPercent,
    int DaysWithData,
    int Nights,
    int NightsInRange,
    int? CalmestHour);
