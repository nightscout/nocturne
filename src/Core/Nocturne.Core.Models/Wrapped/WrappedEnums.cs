using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Wrapped;

/// <summary>Why a year in review is not available to the caller.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedUnavailableReason>))]
public enum WrappedUnavailableReason
{
    /// <summary>The date is outside the window: 1 December to 31 January.</summary>
    NotInWindow,

    NotEnoughData,

    /// <summary>The caller may read only the last 24 hours.</summary>
    HistoryLimited,

    /// <summary>A public share link: the story is for the person and the people they let in.</summary>
    PublicShare,

    /// <summary>The caller may not read glucose, which every slide is built on.</summary>
    NoGlucoseAccess,

    /// <summary>The tenant has no timezone, so its local year has no start or end.</summary>
    NoTimeZone,

    /// <summary>Only a refusal to make a public link: the tenant holds the most links that work. A story never carries it.</summary>
    TooManyLinks,

    /// <summary>
    /// Only a refusal to make a public card link: the story has no slide of the asked kind, or that kind is never
    /// made public. A story never carries it.
    /// </summary>
    SlideNotInStory,
}

[JsonConverter(typeof(JsonStringEnumConverter<WrappedUnit>))]
public enum WrappedUnit
{
    [JsonStringEnumMemberName("mmol")] Mmol,

    [JsonStringEnumMemberName("mgdl")] Mgdl,
}

/// <summary>The chapters of the story, in story order.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedChapter>))]
public enum WrappedChapter
{
    Cover,
    Numbers,
    Moments,
    Rhythm,
    Meals,
    Odd,
    Nights,
    Growth,
    Back,
    Crew,
    Coda,
}

/// <summary>
/// The kind of a slide. Each kind names the one payload property of <see cref="WrappedSlide"/> that is set.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedSlideKind>))]
public enum WrappedSlideKind
{
    [JsonStringEnumMemberName("cover")] Cover,
    [JsonStringEnumMemberName("readings")] Readings,
    [JsonStringEnumMemberName("kit")] Kit,
    [JsonStringEnumMemberName("decisions")] Decisions,
    [JsonStringEnumMemberName("loop")] Loop,
    [JsonStringEnumMemberName("sharedWork")] SharedWork,
    [JsonStringEnumMemberName("bestDay")] BestDay,
    [JsonStringEnumMemberName("longestRun")] LongestRun,
    [JsonStringEnumMemberName("fullDays")] FullDays,
    [JsonStringEnumMemberName("bestMonth")] BestMonth,
    [JsonStringEnumMemberName("goldenHour")] GoldenHour,
    [JsonStringEnumMemberName("weekday")] Weekday,
    [JsonStringEnumMemberName("typicalDay")] TypicalDay,
    [JsonStringEnumMemberName("archetype")] Archetype,
    [JsonStringEnumMemberName("steadyMeals")] SteadyMeals,
    [JsonStringEnumMemberName("preBolus")] PreBolus,
    [JsonStringEnumMemberName("walks")] Walks,
    [JsonStringEnumMemberName("favourite")] Favourite,
    [JsonStringEnumMemberName("neverSeen")] NeverSeen,
    [JsonStringEnumMemberName("repeatedDigits")] RepeatedDigits,
    [JsonStringEnumMemberName("dateMatch")] DateMatch,
    [JsonStringEnumMemberName("clockMatch")] ClockMatch,
    [JsonStringEnumMemberName("noonMidnight")] NoonMidnight,
    [JsonStringEnumMemberName("fiveInARow")] FiveInARow,
    [JsonStringEnumMemberName("milestone")] Milestone,
    [JsonStringEnumMemberName("flattestHour")] FlattestHour,
    [JsonStringEnumMemberName("carbNumber")] CarbNumber,
    [JsonStringEnumMemberName("signatureBolus")] SignatureBolus,
    [JsonStringEnumMemberName("teacup")] Teacup,
    [JsonStringEnumMemberName("tower")] Tower,
    [JsonStringEnumMemberName("steps")] Steps,
    [JsonStringEnumMemberName("timeZones")] TimeZones,
    [JsonStringEnumMemberName("heartbeats")] Heartbeats,
    [JsonStringEnumMemberName("compression")] Compression,
    [JsonStringEnumMemberName("bestNight")] BestNight,
    [JsonStringEnumMemberName("sleptSteady")] SleptSteady,
    [JsonStringEnumMemberName("busyNight")] BusyNight,
    [JsonStringEnumMemberName("growth")] Growth,
    [JsonStringEnumMemberName("comingBack")] ComingBack,
    [JsonStringEnumMemberName("crew")] Crew,
    [JsonStringEnumMemberName("lineup")] Lineup,
    [JsonStringEnumMemberName("coda")] Coda,
}

/// <summary>The year's character, from the person's steadiest times and habits.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedArchetype>))]
public enum WrappedArchetype
{
    /// <summary>Nights are the steadiest hours.</summary>
    NightOwl,

    /// <summary>Mornings are the steadiest hours.</summary>
    EarlyBird,

    /// <summary>Weekends are steadier than weekdays.</summary>
    WeekendRider,

    /// <summary>Low glucose variability.</summary>
    SteadyHand,

    /// <summary>Many meals pre-bolused.</summary>
    Planner,

    /// <summary>Many meals followed by a walk.</summary>
    Walker,

    /// <summary>The largest gain in time in range from the start of the year to its end.</summary>
    Climber,
}

/// <summary>A number that describes an archetype. The unit is fixed per id.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedTraitId>))]
public enum WrappedTraitId
{
    /// <summary>Percent in range from 00:00 to 06:00.</summary>
    NightTir,

    /// <summary>Percent of whole nights (22:00 to 07:00) with every reading in range.</summary>
    QuietNights,

    /// <summary>The hour of the day (0 to 23) with the smallest typical spread.</summary>
    CalmestHour,

    /// <summary>Percent in range from 06:00 to 10:00.</summary>
    MorningTir,

    /// <summary>Percent in range on Saturdays and Sundays.</summary>
    WeekendTir,

    /// <summary>Percent in range on Mondays to Fridays.</summary>
    WeekdayTir,

    /// <summary>Percent in range over the year.</summary>
    Tir,

    /// <summary>Coefficient of variation, percent, to 0.1.</summary>
    Cv,

    /// <summary>Glucose management indicator, percent, to 0.1.</summary>
    Gmi,

    /// <summary>Percent of the meals with a manual bolus that were pre-bolused.</summary>
    PreBolusPercent,

    /// <summary>Typical minutes a pre-bolus came before the meal.</summary>
    LeadMinutes,

    /// <summary>Percent of the judged meals that stayed in range for three hours.</summary>
    SteadyMealPercent,

    /// <summary>Percent of the meals on a day with steps that were followed by a walk.</summary>
    WalkPercent,

    /// <summary>Percent in range over the first 90 days with data.</summary>
    TirFrom,

    /// <summary>Percent in range over the last 90 days with data.</summary>
    TirTo,
}

[JsonConverter(typeof(JsonStringEnumConverter<WrappedGrowthFigure>))]
public enum WrappedGrowthFigure
{
    TimeInRange,

    /// <summary>Above 180 mg/dL (10.0 mmol/L), very high included.</summary>
    TimeAbove,

    /// <summary>Above 250 mg/dL (13.9 mmol/L).</summary>
    TimeVeryHigh,

    /// <summary>Below 70 mg/dL (3.9 mmol/L).</summary>
    TimeBelow,

    Gmi,

    Cv,
}

/// <summary>Which way a figure moved to get better.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedDirection>))]
public enum WrappedDirection
{
    Up,
    Down,
}

/// <summary>A well-known structure the year's readings, stacked a millimetre each, are measured against.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedLandmark>))]
public enum WrappedLandmark
{
    BasketballHoop,
    LondonBus,
    Giraffe,
    ChristTheRedeemer,
    NiagaraFalls,
    LeaningTowerOfPisa,
    TajMahal,
    StatueOfLiberty,
    BigBen,
    SydneyHarbourBridge,
    GreatPyramid,
    WashingtonMonument,
    EiffelTower,
    EmpireStateBuilding,
    BurjKhalifa,
}

/// <summary>A well-known route the year's steps are measured against, chosen by the person's region.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedRoute>))]
public enum WrappedRoute
{
    Marathon,
    SydneyToCanberra,
    SydneyToMelbourne,
    SydneyToBrisbane,
    SydneyToCairns,
    PerthToSydney,
    AucklandToWellington,
    CapeReingaToBluff,
    LondonToBrighton,
    LondonToEdinburgh,
    LandsEndToJohnOGroats,
    CaminoFrances,
    ParisToRome,
    LisbonToBerlin,
    NewYorkToBoston,
    NewYorkToChicago,
    AppalachianTrail,
    NewYorkToLosAngeles,
    TorontoToMontreal,
    TorontoToVancouver,
    TokyoToOsaka,
    ShikokuPilgrimage,
    SeoulToBusan,
}

[JsonConverter(typeof(JsonStringEnumConverter<WrappedDeviceKind>))]
public enum WrappedDeviceKind
{
    Cgm,
    Pump,

    /// <summary>An automated insulin delivery app (Loop, Trio, AndroidAPS and the like).</summary>
    AidApp,

    Other,
}
