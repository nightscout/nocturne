import {
  LowAfterDoseCause,
  MealAnnouncementStyle,
  RecurringEventBreakdownKind,
  RecurringEventKind,
  RecurringEventMealSlot,
  RecurringEventNotCheckedReason,
  RecurringEventTimeOfDay,
  type MealAnnouncementProfile,
  type RecurringEventBreakdown,
  type RecurringEventBucket,
  type RecurringEventOccurrence,
  type RecurringEventResult,
  type RecurringEventsRules,
} from "#lib/api/index.js";
import { bgDelta, bgLabel, hourLabel, time, bgText, wholePercent } from "#lib/utils/formatting.js";
import { estimated, shownGlucoseWithUnit } from "#lib/utils/shown-glucose.svelte.js";
import { plural } from "#lib/utils/plural.js";
import { atMinute, twoPlaces } from "./daily-profile-view";
import type { HourBar } from "./loop-health-view";

const MINUTE_MS = 60_000;
const HOUR_MS = 3_600_000;

/** The order the cards are shown in: lows first, then the rises by where they start. */
export const RECURRING_EVENT_ORDER: RecurringEventKind[] = [
  RecurringEventKind.LowAfterDose,
  RecurringEventKind.OvernightLow,
  RecurringEventKind.DropDuringExercise,
  RecurringEventKind.EarlyMorningRise,
  RecurringEventKind.RiseAfterMeal,
  RecurringEventKind.LateRiseAfterMeal,
  RecurringEventKind.RiseWithoutCarbs,
  RecurringEventKind.LongHigh,
];

/** Built per call so wuchale reads it in the current locale. */
export function eventName(kind: RecurringEventKind | undefined): string {
  switch (kind) {
    case RecurringEventKind.LowAfterDose:
      return "Low after a dose";
    case RecurringEventKind.OvernightLow:
      return "Low at night";
    case RecurringEventKind.EarlyMorningRise:
      return "Rise in the early morning";
    case RecurringEventKind.LongHigh:
      return "Long high";
    case RecurringEventKind.RiseAfterMeal:
      return "Rise after a meal";
    case RecurringEventKind.LateRiseAfterMeal:
      return "Late rise after a meal";
    case RecurringEventKind.RiseWithoutCarbs:
      return "Rise with no carbs logged";
    case RecurringEventKind.DropDuringExercise:
      return "Fast decrease during exercise";
    default:
      return "Event";
  }
}

const minutesText = (ms: number | undefined) =>
  plural(Math.round((ms ?? 0) / MINUTE_MS), ["# minute", "# minutes"]);
const hoursText = (ms: number | undefined) => plural((ms ?? 0) / HOUR_MS, ["# hour", "# hours"]);
const clock = (hour: number | undefined) => hourLabel(atMinute((hour ?? 0) * 60));
const glucose = (mgdl: number | undefined) => `${bgText(mgdl ?? 0)} ${bgLabel()}`;

/** How the report finds each event, stated from the rules the API applied. */
export function howFound(
  kind: RecurringEventKind | undefined,
  r: RecurringEventsRules | undefined,
  options: { siteDays?: boolean } = {}
): string {
  const low = glucose(r?.lowMgdl);
  const high = glucose(r?.highMgdl);
  const episode = minutesText(r?.episodeMs);
  switch (kind) {
    case RecurringEventKind.LowAfterDose:
      return `A low is glucose below ${low} for ${episode} or more. The report counts a low that starts in the ${hoursText(r?.doseLookbackMs)} after a manual bolus. There must be no carbs logged from ${minutesText(r?.carbsAfterDoseMs)} after the bolus to the low. A bolus in the last ${minutesText(r?.bolusBeforeLowMs)} before the low is not counted. A rise with no carbs logged is also a dose when it started ${minutesText(r?.riseBeforeLowMs)} or more before the low. The rise must also have a manual bolus, or ${twoPlaces(r?.riseAutomaticBolusUnits ?? 0)} U or more of automatic boluses before the low starts. The cause is the last dose before the low. A bolus with carbs logged from ${minutesText(r?.mealBolusCarbsBeforeMs)} before it to ${minutesText(r?.mealBolusCarbsAfterMs)} after it is a meal bolus.`;
    case RecurringEventKind.OvernightLow:
      return `A low is glucose below ${low} for ${episode} or more. The report counts a low that starts from ${clock(r?.overnightFromHour)} to ${clock(r?.overnightToHour)}.`;
    case RecurringEventKind.EarlyMorningRise:
      return `For each night, the report finds the largest increase from ${clock(r?.earlyRiseFromHour)} to ${clock(r?.earlyRiseToHour)}. It counts the increase when it is more than ${bgDelta(r?.earlyRiseMgdl ?? 0, false)} ${bgLabel()}. From ${clock(r?.earlyRiseCutoffFromHour)}, the time stops at the first carbs or the first manual bolus. It also stops at the first rise with no carbs logged that increases ${bgDelta(r?.earlyRiseFastMgdl ?? 0, false)} ${bgLabel()} or more in ${minutesText(r?.earlyRiseFastWithinMs)}. A slower rise does not stop the time. A night with a low after midnight is not counted. An increase that starts below ${low} is not counted. The report does not check a night with less than ${hoursText(r?.earlyRiseMinimumWindowMs)} of time. It also does not check a night with less than ${wholePercent((r?.earlyRiseMinimumReadingShare ?? 0) * 100)} of its CGM readings.`;
    case RecurringEventKind.LongHigh:
      return (
        `A high is glucose above ${high} for ${episode} or more. The report counts a high of more than ${hoursText(r?.longHighMs)}. There must be no carbs and no rise with no carbs logged from ${hoursText(r?.longHighCarbFreeBeforeMs)} before it to its end.` +
        ((options.siteDays ?? true) ? ` ${siteDayRule(r)}` : "")
      );
    case RecurringEventKind.RiseAfterMeal:
      return `A meal is ${r?.mealMinimumGrams ?? 0} g of carbs or more. Carb entries in the ${minutesText(r?.mealMergeMs)} after the first entry are part of the same meal. The report counts a meal when glucose increases more than ${bgDelta(r?.mealRiseMgdl ?? 0, false)} ${bgLabel()} in the ${hoursText(r?.mealRiseWindowMs)} after it. Glucose must also go above ${high}.`;
    case RecurringEventKind.LateRiseAfterMeal:
      return `The report counts a meal of ${r?.lateRiseMinimumGrams ?? 0} g of carbs or more with glucose in range ${hoursText(r?.lateRiseInRangeAtMs)} after it. Glucose must also be above ${high} from ${hoursText(r?.lateRiseFromMs)} to ${hoursText(r?.lateRiseToMs)} after the meal. Carbs logged from ${minutesText(r?.lateRiseCarbFreeFromMs)} to ${hoursText(r?.lateRiseToMs)} after the meal stop the count.`;
    case RecurringEventKind.RiseWithoutCarbs:
      return `The report counts a glucose increase with no carbs logged. Glucose must go above ${high} in the ${hoursText(r?.riseAboveRangeWithinMs)} after the increase starts. A rise ${hoursText(r?.lateRiseInRangeAtMs)} to ${hoursText(r?.lateRiseToMs)} after a meal that the late rise rule counts is not counted here. Each rise shows the manual bolus from ${minutesText(r?.riseBolusBeforeMs)} before the rise starts to ${minutesText(r?.riseBolusAfterMs)} after it. It also shows the automatic boluses in the ${hoursText(r?.riseAutomaticBolusMs)} after the rise starts.`;
    case RecurringEventKind.DropDuringExercise:
      return `The report finds the largest decrease in ${minutesText(r?.exerciseDropWithinMs)} or less during exercise, or in the ${hoursText(r?.exerciseAfterMs)} after it. It counts the decrease when it is more than ${bgDelta(r?.exerciseDropMgdl ?? 0, false)} ${bgLabel()}. Exercise that starts during a low, or in the ${minutesText(r?.exerciseAfterLowMs)} after a low, is not counted. The filters can remove part of an exercise session, or part of the ${hoursText(r?.exerciseAfterMs)} after it. Then the report does not check that session.`;
    default:
      return "";
  }
}

function siteDayRule(r: RecurringEventsRules | undefined): string {
  return `Day 1 of a site is the first 24 hours after the last site change. A high that starts ${plural((r?.siteChangeLookbackMs ?? 0) / (24 * HOUR_MS), ["# day", "# days"])} or more after the last site change has no site day.`;
}

export function notCheckedText(reason: RecurringEventNotCheckedReason | undefined): string {
  switch (reason) {
    case RecurringEventNotCheckedReason.NoGlucose:
      return "There are no CGM readings in the analyzed time.";
    case RecurringEventNotCheckedReason.MealsNotLogged:
      return "This rule starts from a logged meal, and meals are not logged with carbs in this range.";
    case RecurringEventNotCheckedReason.TooLittleAnalysedTime:
      return "This rule starts from a logged meal. The analyzed time is too short to find how meals are logged.";
    case RecurringEventNotCheckedReason.ExerciseMasked:
      return "The filters remove part of the time of each exercise session, so the report did not check this rule.";
    default:
      return "";
  }
}

/** The exercise sessions a fast decrease was not checked in, when there are some; null otherwise. */
export function exerciseSessionsText(
  event: RecurringEventResult | null | undefined
): string | null {
  const notChecked = event?.exerciseSessionsNotChecked ?? 0;
  if (notChecked === 0) return null;
  const sessions = notChecked + (event?.exerciseSessionsChecked ?? 0);
  return `Of ${plural(sessions, ["# exercise session", "# exercise sessions"])}, ${plural(notChecked, ["# is not checked because the filters remove part of its time.", "# are not checked because the filters remove part of their time."])}`;
}

/** One low's cause, as a figure of the occurrence. */
function causeFigure(cause: LowAfterDoseCause): string {
  switch (cause) {
    case LowAfterDoseCause.CorrectionBolus:
      return "After a correction bolus";
    case LowAfterDoseCause.MealBolus:
      return "After a meal bolus";
    case LowAfterDoseCause.BolusBeforeRise:
      return "After a bolus for a rise with no carbs logged";
    case LowAfterDoseCause.AutomaticBolusesAfterRise:
      return "After automatic boluses for a rise with no carbs logged";
    default:
      return "After a dose";
  }
}

/** How many of the lows, `part`, had one cause. */
function causeLine(part: string, cause: LowAfterDoseCause | undefined): string {
  switch (cause) {
    case LowAfterDoseCause.CorrectionBolus:
      return `${part} came after a correction bolus.`;
    case LowAfterDoseCause.MealBolus:
      return `${part} came after a meal bolus.`;
    case LowAfterDoseCause.BolusBeforeRise:
      return `${part} came after a bolus for a rise with no carbs logged.`;
    case LowAfterDoseCause.AutomaticBolusesAfterRise:
      return `${part} came after automatic boluses for a rise with no carbs logged.`;
    default:
      return `${part} came after a dose.`;
  }
}

const TIME_OF_DAY: Record<RecurringEventTimeOfDay, [number, number]> = {
  [RecurringEventTimeOfDay.Night]: [0, 6],
  [RecurringEventTimeOfDay.Morning]: [6, 11],
  [RecurringEventTimeOfDay.Midday]: [11, 15],
  [RecurringEventTimeOfDay.Afternoon]: [15, 18],
  [RecurringEventTimeOfDay.Evening]: [18, 24],
};

const MEAL_SLOT: Record<
  Exclude<RecurringEventMealSlot, RecurringEventMealSlot.Other>,
  [number, number]
> = {
  [RecurringEventMealSlot.Breakfast]: [4, 10],
  [RecurringEventMealSlot.Lunch]: [10, 15],
  [RecurringEventMealSlot.Dinner]: [17, 22],
};

function timeOfDayLine(part: string, slot: RecurringEventTimeOfDay | undefined): string {
  const [from, to] = TIME_OF_DAY[slot ?? RecurringEventTimeOfDay.Night];
  return `${part} occurred from ${clock(from)} to ${clock(to)}.`;
}

function mealSlotLine(part: string, slot: RecurringEventMealSlot | undefined): string {
  if (slot == null || slot === RecurringEventMealSlot.Other)
    return `${part} occurred outside meal times.`;
  const [from, to] = MEAL_SLOT[slot];
  switch (slot) {
    case RecurringEventMealSlot.Breakfast:
      return `${part} occurred at breakfast time, from ${clock(from)} to ${clock(to)}.`;
    case RecurringEventMealSlot.Lunch:
      return `${part} occurred at lunch time, from ${clock(from)} to ${clock(to)}.`;
    case RecurringEventMealSlot.Dinner:
      return `${part} occurred at dinner time, from ${clock(from)} to ${clock(to)}.`;
  }
}

/** The first buckets a breakdown names; the rest are in the occurrences. */
const BUCKETS_SHOWN = 3;

/** One sentence for each of the first buckets of a breakdown, the most common first. */
export function breakdownLines(
  breakdown: RecurringEventBreakdown | undefined,
  count: number,
  rules: RecurringEventsRules | undefined
): string[] {
  if (breakdown == null) return [];
  const of = breakdown.of ?? 0;
  const part = (b: RecurringEventBucket) => `${b.count ?? 0} of ${of}`;
  const buckets = (breakdown.buckets ?? []).slice(0, BUCKETS_SHOWN);
  switch (breakdown.kind) {
    case RecurringEventBreakdownKind.Cause:
      return buckets.map((b) => causeLine(part(b), b.cause));
    case RecurringEventBreakdownKind.TwoHourWindow:
      return buckets.map(
        (b) => `${part(b)} started from ${clock(b.startHour)} to ${clock((b.startHour ?? 0) + 2)}.`
      );
    case RecurringEventBreakdownKind.MedianStart:
      return buckets.flatMap((b) => [
        `The median start time is ${time(atMinute(b.minuteOfDay ?? 0))}.`,
        `It occurred on ${b.count ?? 0} of ${plural(of, ["# night checked.", "# nights checked."])}`,
      ]);
    case RecurringEventBreakdownKind.SiteDay:
      return buckets.map(
        (b) => `${part(b)} occurred on day ${b.siteDay ?? 0} of an infusion site.`
      );
    case RecurringEventBreakdownKind.TimeOfDay:
      return buckets.map((b) => timeOfDayLine(part(b), b.timeOfDay));
    case RecurringEventBreakdownKind.MealSlot:
      return buckets.map((b) => mealSlotLine(part(b), b.mealSlot));
    case RecurringEventBreakdownKind.ManualBolusNearRise:
      return buckets.map(
        (b) =>
          `${part(b)} had a manual bolus from ${minutesText(rules?.riseBolusBeforeMs)} before the rise started to ${minutesText(rules?.riseBolusAfterMs)} after it.`
      );
    case RecurringEventBreakdownKind.IobAbove:
      return buckets.flatMap((b) => [
        `${part(b)} started with more than ${twoPlaces(rules?.exerciseIobUnits ?? 0)} U of insulin on board.`,
        ...(of < count ? [`Insulin on board is known for ${of} of ${count}.`] : []),
      ]);
    default:
      return [];
  }
}

/** The figures of one occurrence that its rule records, in a short line. */
export function occurrenceFigures(o: RecurringEventOccurrence): string[] {
  const units = bgLabel();
  const figures: string[] = [];
  if (o.cause != null) figures.push(causeFigure(o.cause));
  if (o.hoursAfterDose != null) figures.push(`${twoPlaces(o.hoursAfterDose)} h after the dose`);
  if (o.grams != null) figures.push(`${o.grams} g carbs`);
  if (o.fatGrams != null) figures.push(`${o.fatGrams} g fat`);
  if (o.proteinGrams != null) figures.push(`${o.proteinGrams} g protein`);
  const { startOutsideSensorRange: startSide, peakOutsideSensorRange: peakSide } = o;
  if (o.startGlucose != null && o.peak != null)
    figures.push(
      `${startSide || peakSide ? shownGlucoseWithUnit(o.startGlucose, startSide) : bgText(o.startGlucose)} to ${shownGlucoseWithUnit(o.peak, peakSide)}`
    );
  else if (o.startGlucose != null)
    figures.push(`Start ${shownGlucoseWithUnit(o.startGlucose, startSide)}`);
  else if (o.peak != null) figures.push(`Peak ${shownGlucoseWithUnit(o.peak, peakSide)}`);
  if (o.rise != null) figures.push(`Increase ${bgDelta(o.rise, false)} ${units}`);
  if (o.drop != null) figures.push(`Decrease ${bgDelta(o.drop, false)} ${units}`);
  if (o.nadir != null)
    figures.push(`Lowest ${shownGlucoseWithUnit(o.nadir, o.nadirOutsideSensorRange)}`);
  if (o.mean != null) figures.push(`Mean ${estimated(bgText(o.mean), o.meanIsEstimate)} ${units}`);
  if (o.hoursAfterMeal != null)
    figures.push(`Peak ${twoPlaces(o.hoursAfterMeal)} h after the meal`);
  if (o.minutes != null) figures.push(plural(Math.round(o.minutes), ["# minute", "# minutes"]));
  if (o.siteDay != null) figures.push(`Site day ${o.siteDay}`);
  if (o.manualBolusUnits != null)
    figures.push(manualBolusFigure(o.manualBolusUnits, o.manualBolusMinutesFromRise ?? 0));
  if (o.automaticBolusUnits != null)
    figures.push(`Automatic boluses ${twoPlaces(o.automaticBolusUnits)} U`);
  if (o.iob != null) figures.push(`IOB ${twoPlaces(o.iob)} U`);
  return figures;
}

/** What the range's meal logging is, in one line. */
export function mealAnnouncementText(profile: MealAnnouncementProfile | undefined | null): string {
  switch (profile?.style) {
    case MealAnnouncementStyle.Announced:
      return "Meals are logged with carbs in this range.";
    case MealAnnouncementStyle.Partial:
      return "Only some meals are logged with carbs in this range. The rules that start from a meal count only the logged meals.";
    case MealAnnouncementStyle.Unannounced:
      return "Meals are not logged with carbs in this range. The report does not check the rules that start from a meal.";
    default:
      return "The analyzed time is too short to find how meals are logged.";
  }
}

/**
 * A rise's manual bolus and when it was given, from the minutes between the start of the rise and
 * the bolus.
 */
function manualBolusFigure(units: number, minutesFromRise: number): string {
  const minutes = Math.round(minutesFromRise);
  const bolus = `Manual bolus ${twoPlaces(units)} U`;
  if (minutes < 0)
    return `${bolus}, ${plural(-minutes, ["# minute before the rise started", "# minutes before the rise started"])}`;
  if (minutes > 0)
    return `${bolus}, ${plural(minutes, ["# minute after the rise started", "# minutes after the rise started"])}`;
  return `${bolus}, when the rise started`;
}

export function countText(count: number): string {
  return plural(count, ["# event", "# events"]);
}

/**
 * The compared range's result for the same rule, in one line; null when the compared range has
 * none.
 */
export function comparedText(other: RecurringEventResult | null): string {
  if (other == null) return "Compared range: no result.";
  if (other.notCheckedReason != null) return "Compared range: not checked.";
  const times = plural(other.count ?? 0, ["# time", "# times"]);
  return other.perWeek == null
    ? `Compared range: ${times}, no rate for each week.`
    : `Compared range: ${times}, ${twoPlaces(other.perWeek)} each week.`;
}

/** The hour of the day as a span, for the chart's readout. */
export function hourText(hour: number): string {
  return `${time(atMinute(hour * 60))}–${time(atMinute((hour + 1) * 60))}`;
}

/** A rule's count at each hour of the day, as bars; none for a missing result. */
export function hourBars(event: RecurringEventResult | null | undefined): HourBar[] {
  return (event?.byHour ?? []).map((value, hour) => ({ hour, value, sparse: false }));
}

/**
 * The top of a count axis: the largest hourly count, and at least 2, so every tick is a whole
 * number.
 */
export function countAxisEnd(events: (RecurringEventResult | null | undefined)[]): number {
  return Math.max(2, ...events.flatMap((e) => e?.byHour ?? []));
}

/** A count axis tick: whole numbers only. */
export function countTick(value: number): string {
  return Number.isInteger(value) ? String(value) : "";
}
