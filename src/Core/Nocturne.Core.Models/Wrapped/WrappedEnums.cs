using System.Runtime.Serialization;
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

/// <summary>The glucose unit a story is written in. Its wire names are its own, not <see cref="Configuration.GlucoseUnitDefaults"/>'s: the web compares a story's unit against "mgdl".</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WrappedUnit>))]
public enum WrappedUnit
{
    [EnumMember(Value = "mmol"), JsonStringEnumMemberName("mmol")] Mmol,

    [EnumMember(Value = "mgdl"), JsonStringEnumMemberName("mgdl")] Mgdl,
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
    [EnumMember(Value = "cover"), JsonStringEnumMemberName("cover")] Cover,
    [EnumMember(Value = "readings"), JsonStringEnumMemberName("readings")] Readings,
    [EnumMember(Value = "kit"), JsonStringEnumMemberName("kit")] Kit,
    [EnumMember(Value = "decisions"), JsonStringEnumMemberName("decisions")] Decisions,
    [EnumMember(Value = "loop"), JsonStringEnumMemberName("loop")] Loop,
    [EnumMember(Value = "sharedWork"), JsonStringEnumMemberName("sharedWork")] SharedWork,
    [EnumMember(Value = "bestDay"), JsonStringEnumMemberName("bestDay")] BestDay,
    [EnumMember(Value = "longestRun"), JsonStringEnumMemberName("longestRun")] LongestRun,
    [EnumMember(Value = "fullDays"), JsonStringEnumMemberName("fullDays")] FullDays,
    [EnumMember(Value = "bestMonth"), JsonStringEnumMemberName("bestMonth")] BestMonth,
    [EnumMember(Value = "goldenHour"), JsonStringEnumMemberName("goldenHour")] GoldenHour,
    [EnumMember(Value = "weekday"), JsonStringEnumMemberName("weekday")] Weekday,
    [EnumMember(Value = "typicalDay"), JsonStringEnumMemberName("typicalDay")] TypicalDay,
    [EnumMember(Value = "archetype"), JsonStringEnumMemberName("archetype")] Archetype,
    [EnumMember(Value = "steadyMeals"), JsonStringEnumMemberName("steadyMeals")] SteadyMeals,
    [EnumMember(Value = "preBolus"), JsonStringEnumMemberName("preBolus")] PreBolus,
    [EnumMember(Value = "walks"), JsonStringEnumMemberName("walks")] Walks,
    [EnumMember(Value = "favourite"), JsonStringEnumMemberName("favourite")] Favourite,
    [EnumMember(Value = "neverSeen"), JsonStringEnumMemberName("neverSeen")] NeverSeen,
    [EnumMember(Value = "repeatedDigits"), JsonStringEnumMemberName("repeatedDigits")] RepeatedDigits,
    [EnumMember(Value = "dateMatch"), JsonStringEnumMemberName("dateMatch")] DateMatch,
    [EnumMember(Value = "clockMatch"), JsonStringEnumMemberName("clockMatch")] ClockMatch,
    [EnumMember(Value = "noonMidnight"), JsonStringEnumMemberName("noonMidnight")] NoonMidnight,
    [EnumMember(Value = "fiveInARow"), JsonStringEnumMemberName("fiveInARow")] FiveInARow,
    [EnumMember(Value = "milestone"), JsonStringEnumMemberName("milestone")] Milestone,
    [EnumMember(Value = "flattestHour"), JsonStringEnumMemberName("flattestHour")] FlattestHour,
    [EnumMember(Value = "carbNumber"), JsonStringEnumMemberName("carbNumber")] CarbNumber,
    [EnumMember(Value = "signatureBolus"), JsonStringEnumMemberName("signatureBolus")] SignatureBolus,
    [EnumMember(Value = "teacup"), JsonStringEnumMemberName("teacup")] Teacup,
    [EnumMember(Value = "tower"), JsonStringEnumMemberName("tower")] Tower,
    [EnumMember(Value = "steps"), JsonStringEnumMemberName("steps")] Steps,
    [EnumMember(Value = "timeZones"), JsonStringEnumMemberName("timeZones")] TimeZones,
    [EnumMember(Value = "heartbeats"), JsonStringEnumMemberName("heartbeats")] Heartbeats,
    [EnumMember(Value = "compression"), JsonStringEnumMemberName("compression")] Compression,
    [EnumMember(Value = "bestNight"), JsonStringEnumMemberName("bestNight")] BestNight,
    [EnumMember(Value = "sleptSteady"), JsonStringEnumMemberName("sleptSteady")] SleptSteady,
    [EnumMember(Value = "busyNight"), JsonStringEnumMemberName("busyNight")] BusyNight,
    [EnumMember(Value = "growth"), JsonStringEnumMemberName("growth")] Growth,
    [EnumMember(Value = "comingBack"), JsonStringEnumMemberName("comingBack")] ComingBack,
    [EnumMember(Value = "crew"), JsonStringEnumMemberName("crew")] Crew,
    [EnumMember(Value = "lineup"), JsonStringEnumMemberName("lineup")] Lineup,
    [EnumMember(Value = "coda"), JsonStringEnumMemberName("coda")] Coda,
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
