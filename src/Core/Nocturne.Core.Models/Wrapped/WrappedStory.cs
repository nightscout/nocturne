namespace Nocturne.Core.Models.Wrapped;

// Glucose values are mg/dL unless a field is named "displayed" or "value": those are in the
// person's unit (WrappedStory.Unit), mmol/L to 0.1 or whole mg/dL. "Day" is the 0-based day index
// in the story's window, "minute" the local minute of the day. Traces are five-minute wall-clock
// samples in mg/dL to 0.1, null for gaps. Local dates and times carry no offset: they are in
// WrappedStory.TimeZone.

/// <summary>Whether the caller has a year in review now, and when the window opens and closes.</summary>
/// <param name="Year">The year the story covers when available; else the year of the next window.</param>
/// <param name="Final">The period is over, so the story no longer changes. True whenever it is available.</param>
/// <param name="From">The first local date the story of <paramref name="Year"/> covers: 1 December of the year before.</param>
/// <param name="To">The last local date it covers, inclusive: 30 November of <paramref name="Year"/>.</param>
/// <param name="OpensOn">1 December of <paramref name="Year"/>.</param>
/// <param name="ClosesOn">31 January of the year after <paramref name="Year"/>.</param>
/// <param name="Reason">Why it is not available; null when it is.</param>
public sealed record WrappedAvailability(
    bool Available,
    int Year,
    bool Final,
    DateOnly From,
    DateOnly To,
    DateOnly OpensOn,
    DateOnly ClosesOn,
    WrappedUnavailableReason? Reason);

/// <summary>The composed year in review, or the reason there is none (<see cref="Reason"/>).</summary>
public sealed class WrappedStory
{
    public int Year { get; init; }

    /// <summary>The period is over, so the story no longer changes.</summary>
    public bool Final { get; init; }

    /// <summary>1 December of the year before <see cref="Year"/>; day 0.</summary>
    public DateOnly From { get; init; }

    /// <summary>30 November of <see cref="Year"/>; inclusive.</summary>
    public DateOnly To { get; init; }

    /// <summary>IANA id of the zone local days and times are read in.</summary>
    public string? TimeZone { get; init; }

    public WrappedUnit Unit { get; init; }

    /// <summary>The caller's clock: true for 12-hour, false for 24-hour, null when neither the caller nor the tenant chose.</summary>
    public bool? Hour12 { get; init; }

    public double RangeLowMgdl { get; init; }

    public double RangeHighMgdl { get; init; }

    /// <summary>The persistent dots: up to four readings per day with data.</summary>
    public IReadOnlyList<WrappedDot> Dots { get; init; } = [];

    /// <summary>One per local day of the window.</summary>
    public IReadOnlyList<WrappedDay> Days { get; init; } = [];

    /// <summary>The story in order, without chapter cards.</summary>
    public IReadOnlyList<WrappedSlide> Slides { get; init; } = [];

    /// <summary>The cover, chapter cards and timed slides; the coda is outside it.</summary>
    public double RuntimeSeconds { get; init; }

    /// <summary>Why there is no story; null when there is one.</summary>
    public WrappedUnavailableReason? Reason { get; init; }
}

public sealed record WrappedDot(int Day, int Minute, double Mgdl);

/// <param name="TirPercent">Null for a day with readings over less than half of it.</param>
/// <param name="Full">Every sample in range over at least 90% of the day.</param>
/// <param name="Coverage">Share of the day's five-minute samples with a reading, 0 to 1.</param>
/// <param name="Steps">Steps recorded that day; null without a step record or without access to steps.</param>
public sealed record WrappedDay(int Day, DateOnly Date, int? TirPercent, bool Full, double Coverage, int? Steps);

/// <summary>
/// One slide. Exactly one payload is set: the one named after <see cref="Kind"/>.
/// </summary>
public sealed record WrappedSlide
{
    public WrappedSlideKind Kind { get; init; }

    public WrappedChapter Chapter { get; init; }

    /// <summary>How long the slide stays before the story moves on.</summary>
    public double Seconds { get; init; }

    public WrappedCoverPayload? Cover { get; init; }
    public WrappedCountPayload? Readings { get; init; }
    public WrappedKitPayload? Kit { get; init; }
    public WrappedDecisionsPayload? Decisions { get; init; }
    public WrappedLoopPayload? Loop { get; init; }
    public WrappedSharedWorkPayload? SharedWork { get; init; }
    public WrappedBestDayPayload? BestDay { get; init; }
    public WrappedLongestRunPayload? LongestRun { get; init; }
    public WrappedCountPayload? FullDays { get; init; }
    public WrappedBestMonthPayload? BestMonth { get; init; }
    public WrappedGoldenHourPayload? GoldenHour { get; init; }
    public WrappedWeekdayPayload? Weekday { get; init; }
    public WrappedTypicalDayPayload? TypicalDay { get; init; }
    public WrappedArchetypePayload? Archetype { get; init; }
    public WrappedSteadyMealsPayload? SteadyMeals { get; init; }
    public WrappedPreBolusPayload? PreBolus { get; init; }
    public WrappedWalksPayload? Walks { get; init; }
    public WrappedFavouritePayload? Favourite { get; init; }
    public WrappedNeverSeenPayload? NeverSeen { get; init; }
    public WrappedRepeatedDigitsPayload? RepeatedDigits { get; init; }
    public WrappedDateMatchPayload? DateMatch { get; init; }
    public WrappedClockMatchPayload? ClockMatch { get; init; }
    public WrappedNoonMidnightPayload? NoonMidnight { get; init; }
    public WrappedFiveInARowPayload? FiveInARow { get; init; }
    public WrappedMilestonePayload? Milestone { get; init; }
    public WrappedFlattestHourPayload? FlattestHour { get; init; }
    public WrappedCarbNumberPayload? CarbNumber { get; init; }
    public WrappedSignatureBolusPayload? SignatureBolus { get; init; }
    public WrappedTeacupPayload? Teacup { get; init; }
    public WrappedTowerPayload? Tower { get; init; }
    public WrappedStepsPayload? Steps { get; init; }
    public WrappedTimeZonesPayload? TimeZones { get; init; }
    public WrappedHeartbeatsPayload? Heartbeats { get; init; }
    public WrappedCountPayload? Compression { get; init; }
    public WrappedBestNightPayload? BestNight { get; init; }
    public WrappedSleptSteadyPayload? SleptSteady { get; init; }
    public WrappedBusyNightPayload? BusyNight { get; init; }
    public WrappedGrowthPayload? Growth { get; init; }
    public WrappedComingBackPayload? ComingBack { get; init; }
    public WrappedCrewPayload? Crew { get; init; }
    public WrappedLineupPayload? Lineup { get; init; }
    public WrappedCodaPayload? Coda { get; init; }
}
