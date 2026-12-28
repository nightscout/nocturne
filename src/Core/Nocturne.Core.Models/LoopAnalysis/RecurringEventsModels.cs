using System.Text.Json.Serialization;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.LoopAnalysis;

/// <summary>An event the Recurring events page counts, each found by one fixed rule.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecurringEventKind>))]
public enum RecurringEventKind
{
    /// <summary>A low that starts within hours of a manual bolus, or of an unannounced rise the user or the loop dosed for, with no carbs after the dose.</summary>
    LowAfterDose,

    /// <summary>A low that starts between local midnight and 06:00.</summary>
    OvernightLow,

    /// <summary>A rise between 03:00 and 08:00 on a night with no low, before the first carbs, bolus or rise.</summary>
    EarlyMorningRise,

    /// <summary>A high of more than three hours with no carbs and no unannounced rise from an hour before it.</summary>
    LongHigh,

    /// <summary>A logged meal followed by a rise to above range within two hours.</summary>
    RiseAfterMeal,

    /// <summary>A logged meal in range two hours after it, then above range three to six hours after it.</summary>
    LateRiseAfterMeal,

    /// <summary>An unannounced rise that goes above range within two hours.</summary>
    RiseWithoutCarbs,

    /// <summary>A fast drop during exercise or the hour after it.</summary>
    DropDuringExercise,
}

/// <summary>Why a detector was not checked.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecurringEventNotCheckedReason>))]
public enum RecurringEventNotCheckedReason
{
    /// <summary>No CGM reading falls in the analysed time.</summary>
    NoGlucose,

    /// <summary>
    /// Meals are not logged (<see cref="MealAnnouncementStyle.Unannounced"/>), so a rule that starts
    /// from a logged meal has nothing to start from.
    /// </summary>
    MealsNotLogged,

    /// <summary>
    /// The analysed time is too short to tell how meals are logged (no
    /// <see cref="MealAnnouncementProfile"/>, or one with no <see cref="MealAnnouncementProfile.Style"/>),
    /// so a rule that starts from a logged meal is not checked.
    /// </summary>
    TooLittleAnalysedTime,

    /// <summary>
    /// The filters remove part of the time of every exercise interval in the range, so none was
    /// checked (<see cref="RecurringEventResult.ExerciseSessionsNotChecked"/>).
    /// </summary>
    ExerciseMasked,
}

/// <summary>What a detector's breakdown groups its occurrences by.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecurringEventBreakdownKind>))]
public enum RecurringEventBreakdownKind
{
    /// <summary>By <see cref="LowAfterDoseCause"/>; every cause found, the most common first.</summary>
    Cause,

    /// <summary>The two-hour local window holding the most occurrences (<see cref="RecurringEventBucket.StartHour"/>).</summary>
    TwoHourWindow,

    /// <summary>
    /// The median local start time (<see cref="RecurringEventBucket.MinuteOfDay"/>), and the share of
    /// the nights with enough data that had one.
    /// </summary>
    MedianStart,

    /// <summary>By day of the infusion site (<see cref="RecurringEventBucket.SiteDay"/>), the most common first.</summary>
    SiteDay,

    /// <summary>By <see cref="RecurringEventTimeOfDay"/>, the most common first.</summary>
    TimeOfDay,

    /// <summary>By <see cref="RecurringEventMealSlot"/>, the most common first.</summary>
    MealSlot,

    /// <summary>
    /// The share that had a manual bolus from <see cref="RecurringEventsRules.RiseBolusBeforeMs"/> before
    /// the rise starts to <see cref="RecurringEventsRules.RiseBolusAfterMs"/> after it.
    /// </summary>
    ManualBolusNearRise,

    /// <summary>The share, of those whose IOB is known, with more than the rules' IOB on board.</summary>
    IobAbove,
}

/// <summary>What a <see cref="RecurringEventKind.LowAfterDose"/> low followed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LowAfterDoseCause>))]
public enum LowAfterDoseCause
{
    /// <summary>A manual bolus with no carbs logged near it.</summary>
    CorrectionBolus,

    /// <summary>A manual bolus with carbs logged near it.</summary>
    MealBolus,

    /// <summary>A manual bolus before an unannounced rise.</summary>
    BolusBeforeRise,

    /// <summary>Automatic boluses after an unannounced rise that had no manual bolus.</summary>
    AutomaticBolusesAfterRise,
}

/// <summary>A local meal slot: breakfast 04:00 to 10:00, lunch 10:00 to 15:00, dinner 17:00 to 22:00, else other.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecurringEventMealSlot>))]
public enum RecurringEventMealSlot
{
    Breakfast,
    Lunch,
    Dinner,
    Other,
}

/// <summary>A local time of day: night 00:00 to 06:00, morning to 11:00, midday to 15:00, afternoon to 18:00, evening to 24:00.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecurringEventTimeOfDay>))]
public enum RecurringEventTimeOfDay
{
    Night,
    Morning,
    Midday,
    Afternoon,
    Evening,
}

/// <summary>Why the Recurring events page is withheld whole.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RecurringEventsWithheldReason>))]
public enum RecurringEventsWithheldReason
{
    /// <summary>
    /// The caller lacks glucose.read or treatments.read;
    /// <see cref="LoopAnalysisSeries.RecurringEvents"/> is in <see cref="LoopAnalysisResponse.WithheldSeries"/>.
    /// </summary>
    ReadScopes,

    /// <summary>
    /// The caller reads only the last 24 hours. The rules look back up to ten days before an event,
    /// and before the clamp they would see nothing and find what they should reject.
    /// </summary>
    HistoryClamped,
}

/// <summary>
/// One group of a breakdown. Only the field its <see cref="RecurringEventBreakdownKind"/> names is
/// set; the others are null.
/// </summary>
public class RecurringEventBucket
{
    public int Count { get; set; }

    /// <summary><see cref="Count"/> over <see cref="RecurringEventBreakdown.Of"/>, 0 to 1.</summary>
    public double Share { get; set; }

    public LowAfterDoseCause? Cause { get; set; }

    /// <summary>The local hour a two-hour window starts at.</summary>
    public int? StartHour { get; set; }

    /// <summary>A local time, minutes from midnight, to the nearest 15.</summary>
    public int? MinuteOfDay { get; set; }

    /// <summary>The day of the infusion site, 1 for its first 24 hours.</summary>
    public int? SiteDay { get; set; }

    public RecurringEventTimeOfDay? TimeOfDay { get; set; }

    public RecurringEventMealSlot? MealSlot { get; set; }
}

/// <summary>The circumstance a detector's occurrences most often share.</summary>
public class RecurringEventBreakdown
{
    public RecurringEventBreakdownKind Kind { get; set; }

    /// <summary>
    /// What each share is of: the occurrences, or for <see cref="RecurringEventBreakdownKind.MedianStart"/>
    /// the nights with enough data, or for <see cref="RecurringEventBreakdownKind.IobAbove"/> the
    /// occurrences whose IOB is known.
    /// </summary>
    public int Of { get; set; }

    /// <summary>The most common first; on a tie, the earlier in its order.</summary>
    public List<RecurringEventBucket> Buckets { get; set; } = [];
}

/// <summary>
/// One occurrence and the values its detector records. Values a detector does not record are null;
/// glucose is mg/dL and insulin U.
/// </summary>
public class RecurringEventOccurrence
{
    public DateTime At { get; set; }

    /// <summary>The local date, yyyy-MM-dd, Day in review is linked to it by.</summary>
    public string Date { get; set; } = "";

    /// <summary>The local time, HH:mm.</summary>
    public string Time { get; set; } = "";

    /// <summary>Lows: the lowest reading.</summary>
    public double? Nadir { get; set; }

    /// <summary>The side of the sensor's range <see cref="Nadir"/> was past, so it is a stand-in; null when it was measured.</summary>
    public SensorRangeSide? NadirOutsideSensorRange { get; set; }

    /// <summary>Lows and highs: how long the episode lasted. A drop: how long it took.</summary>
    public double? Minutes { get; set; }

    public LowAfterDoseCause? Cause { get; set; }

    /// <summary>A low after a dose: hours from the dose, or from the rise for automatic boluses.</summary>
    public double? HoursAfterDose { get; set; }

    /// <summary>A rise: the reading it started from.</summary>
    public double? StartGlucose { get; set; }

    /// <summary>As <see cref="NadirOutsideSensorRange"/>, for <see cref="StartGlucose"/>.</summary>
    public SensorRangeSide? StartOutsideSensorRange { get; set; }

    /// <summary>A rise: how far it went above <see cref="StartGlucose"/>; null when either end is a stand-in.</summary>
    public double? Rise { get; set; }

    /// <summary>A rise: the highest reading.</summary>
    public double? Peak { get; set; }

    /// <summary>As <see cref="NadirOutsideSensorRange"/>, for <see cref="Peak"/>.</summary>
    public SensorRangeSide? PeakOutsideSensorRange { get; set; }

    /// <summary>A late rise: hours from the meal to <see cref="Peak"/>.</summary>
    public double? HoursAfterMeal { get; set; }

    /// <summary>A long high: the mean reading.</summary>
    public double? Mean { get; set; }

    /// <summary><see cref="Mean"/> counts a reading past the sensor's range with its stand-in number.</summary>
    public bool MeanIsEstimate { get; set; }

    /// <summary>A long high: the day of the infusion site, 1 for its first 24 hours.</summary>
    public int? SiteDay { get; set; }

    /// <summary>A meal: its logged carbs.</summary>
    public double? Grams { get; set; }

    public double? FatGrams { get; set; }

    public double? ProteinGrams { get; set; }

    /// <summary>
    /// A rise with no logged carbs: its manual bolus, the last from
    /// <see cref="RecurringEventsRules.RiseBolusBeforeMs"/> before its start to
    /// <see cref="RecurringEventsRules.RiseBolusAfterMs"/> after it, if any.
    /// </summary>
    public double? ManualBolusUnits { get; set; }

    /// <summary>Minutes from the start of the rise to that bolus: negative before the start, positive after it.</summary>
    public double? ManualBolusMinutesFromRise { get; set; }

    /// <summary>A rise with no logged carbs: the automatic boluses in the hours after its start.</summary>
    public double? AutomaticBolusUnits { get; set; }

    /// <summary>A drop during exercise: how far glucose fell; null when either end is a stand-in.</summary>
    public double? Drop { get; set; }

    /// <summary>A drop during exercise: insulin on board at its start; null where not known.</summary>
    public double? Iob { get; set; }
}

/// <summary>What one detector found in a range.</summary>
public class RecurringEventResult
{
    public RecurringEventKind Kind { get; set; }

    /// <summary>Why the detector was not checked; null when it was.</summary>
    public RecurringEventNotCheckedReason? NotCheckedReason { get; set; }

    /// <summary>
    /// The rule starts from logged meals and only some meals are logged
    /// (<see cref="MealAnnouncementStyle.Partial"/>), so meals that were not logged are not in it.
    /// </summary>
    public bool MealsPartlyLogged { get; set; }

    public int Count { get; set; }

    /// <summary>Occurrences per seven days of analysed time; null with no analysed time.</summary>
    public double? PerWeek { get; set; }

    /// <summary>Null when nothing was found.</summary>
    public RecurringEventBreakdown? Breakdown { get; set; }

    /// <summary>The occurrences by local hour of the day: 24 counts from 00:00.</summary>
    public List<int> ByHour { get; set; } = [];

    /// <summary>Newest first; empty for a comparison range.</summary>
    public List<RecurringEventOccurrence> Occurrences { get; set; } = [];

    /// <summary>
    /// <see cref="RecurringEventKind.DropDuringExercise"/>: the exercise intervals in the range the rule
    /// checked. Null for the other rules, and when the rule was not checked for another reason.
    /// </summary>
    public int? ExerciseSessionsChecked { get; set; }

    /// <summary>
    /// <see cref="RecurringEventKind.DropDuringExercise"/>: the exercise intervals in the range the rule
    /// did not check, because the filters remove part of their time. Null as for
    /// <see cref="ExerciseSessionsChecked"/>.
    /// </summary>
    public int? ExerciseSessionsNotChecked { get; set; }
}

public class RecurringEventsRange
{
    public DateTime From { get; set; }

    public DateTime To { get; set; }

    /// <summary>The share of the analysed time CGM readings cover, 0 to 1; null with no analysed time.</summary>
    public double? GlucoseCoverage { get; set; }

    /// <summary>
    /// How meals were logged over the range, which decides whether the meal rules are checked; null with
    /// no analysed time.
    /// </summary>
    public MealAnnouncementProfile? MealAnnouncement { get; set; }

    /// <summary>One per <see cref="RecurringEventKind"/>, in its order.</summary>
    public List<RecurringEventResult> Events { get; set; } = [];
}

/// <summary>The Recurring events page: the primary range and, when asked for, a comparison.</summary>
public class RecurringEventsReport : LoopAnalysisResponse
{
    /// <summary>Null when the page is withheld (<see cref="WithheldReason"/>) or no timezone resolved.</summary>
    public RecurringEventsRange? Primary { get; set; }

    public RecurringEventsRange? Comparison { get; set; }

    /// <summary>Why the page is withheld whole, when it is; nothing is computed then.</summary>
    public RecurringEventsWithheldReason? WithheldReason { get; set; }

    /// <summary>The thresholds each rule applies, for the copy that states it.</summary>
    public RecurringEventsRules Rules { get; set; } = new();
}

/// <summary>The thresholds behind each rule's wording, in milliseconds, mg/dL, grams and units.</summary>
public class RecurringEventsRules
{
    /// <summary>A reading below this is low, as every report counts lows.</summary>
    public double LowMgdl { get; set; }

    /// <summary>A reading above this is above range.</summary>
    public double HighMgdl { get; set; }

    /// <summary>How long glucose must stay beyond a limit to be an episode.</summary>
    public long EpisodeMs { get; set; }

    /// <summary>Low after a dose: how long before the low a dose is looked for.</summary>
    public long DoseLookbackMs { get; set; }

    /// <summary>Low after a dose: the least time from a manual bolus to the low.</summary>
    public long BolusBeforeLowMs { get; set; }

    /// <summary>Low after a dose: the least time from an unannounced rise to the low.</summary>
    public long RiseBeforeLowMs { get; set; }

    /// <summary>Low after a dose: the least automatic bolus total after a rise that counts as a dose.</summary>
    public double RiseAutomaticBolusUnits { get; set; }

    /// <summary>How long before a rise a manual bolus counts as its bolus.</summary>
    public long RiseBolusBeforeMs { get; set; }

    /// <summary>How long after a rise starts a manual bolus still counts as its bolus.</summary>
    public long RiseBolusAfterMs { get; set; }

    /// <summary>How long after a rise starts its automatic boluses are added.</summary>
    public long RiseAutomaticBolusMs { get; set; }

    /// <summary>Low after a dose: carbs from this long after the dose to the low exclude it.</summary>
    public long CarbsAfterDoseMs { get; set; }

    /// <summary>Low after a dose: a bolus is a meal bolus with carbs from this long before it…</summary>
    public long MealBolusCarbsBeforeMs { get; set; }

    /// <summary>…to this long after it.</summary>
    public long MealBolusCarbsAfterMs { get; set; }

    public int OvernightFromHour { get; set; }

    public int OvernightToHour { get; set; }

    public int EarlyRiseFromHour { get; set; }

    public int EarlyRiseToHour { get; set; }

    /// <summary>Carbs, a manual bolus or a fast rise from this local hour ends the early-morning window.</summary>
    public int EarlyRiseCutoffFromHour { get; set; }

    public double EarlyRiseMgdl { get; set; }

    /// <summary>How much an unannounced rise climbs within <see cref="EarlyRiseFastWithinMs"/> to end an early-rise window.</summary>
    public double EarlyRiseFastMgdl { get; set; }

    public long EarlyRiseFastWithinMs { get; set; }

    public long EarlyRiseMinimumWindowMs { get; set; }

    /// <summary>The share of expected readings a night's window must hold, 0 to 1.</summary>
    public double EarlyRiseMinimumReadingShare { get; set; }

    public long LongHighMs { get; set; }

    /// <summary>Long high: carbs or a rise from this long before it starts exclude it.</summary>
    public long LongHighCarbFreeBeforeMs { get; set; }

    /// <summary>Long high: a site change further back than this gives no site day.</summary>
    public long SiteChangeLookbackMs { get; set; }

    /// <summary>Carb entries this close to the first entry of a meal are part of it.</summary>
    public long MealMergeMs { get; set; }

    public double MealMinimumGrams { get; set; }

    public double MealRiseMgdl { get; set; }

    public long MealRiseWindowMs { get; set; }

    /// <summary>How long before a meal the reading its rise is measured from may be.</summary>
    public long MealStartReadingMs { get; set; }

    public double LateRiseMinimumGrams { get; set; }

    /// <summary>Late rise: glucose is in range this long after the meal…</summary>
    public long LateRiseInRangeAtMs { get; set; }

    /// <summary>…read from the reading nearest it, within this.</summary>
    public long LateRiseReadingToleranceMs { get; set; }

    public long LateRiseFromMs { get; set; }

    public long LateRiseToMs { get; set; }

    /// <summary>Late rise: further carbs from this long after the meal to <see cref="LateRiseToMs"/> exclude it.</summary>
    public long LateRiseCarbFreeFromMs { get; set; }

    /// <summary>Rise with no logged carbs: how long after its start it must go above range.</summary>
    public long RiseAboveRangeWithinMs { get; set; }

    public double ExerciseDropMgdl { get; set; }

    /// <summary>The longest time a drop is measured over.</summary>
    public long ExerciseDropWithinMs { get; set; }

    /// <summary>How long after exercise ends a drop still counts.</summary>
    public long ExerciseAfterMs { get; set; }

    /// <summary>Exercise that starts during a low or within this long after one is skipped.</summary>
    public long ExerciseAfterLowMs { get; set; }

    public double ExerciseIobUnits { get; set; }
}
