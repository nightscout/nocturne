// How the slides write the story's numbers: glucose in the story's unit, times on the story's
// clock, local dates read without a zone shift.
import { WrappedUnit, type SensorRangeSide, type WrappedStory } from "@nocturne/api-client";
import { MGDL_PER_MMOL } from "@nocturne/ui/glucose";
import type { GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import {
  bgText,
  convertToDisplayUnits,
  displayGlucoseText,
  formatLocale,
  getUnitLabel,
  prefersHour12,
} from "#lib/utils/formatting.js";
import { shownGlucose } from "#lib/utils/shown-glucose.svelte.js";

export const isMgdl = (unit: WrappedUnit | undefined) => unit === WrappedUnit.Mgdl;

export const appUnits = (unit: WrappedUnit | undefined): GlucoseUnits =>
  isMgdl(unit) ? "mg/dl" : "mmol";

export const unitLabel = (unit: WrappedUnit | undefined) => getUnitLabel(appUnits(unit));

/** A mg/dL value in the story's unit, as text: whole mg/dL or mmol/L to 0.1. */
export const glucoseText = (mgdl: number, unit: WrappedUnit | undefined) =>
  bgText(mgdl, appUnits(unit));

/** A reading as text with its unit, or LOW or HIGH when it was past the range of the sensor. */
export const readingText = (
  reading: { mgdl?: number; outsideSensorRange?: SensorRangeSide } | undefined,
  unit: WrappedUnit | undefined
) => {
  const text = shownGlucose(reading?.mgdl ?? 0, reading?.outsideSensorRange, appUnits(unit));
  return reading?.outsideSensorRange ? text : `${text} ${unitLabel(unit)}`;
};

/** A mg/dL value as the story's unit shows it, as a number. */
export const shownOf = (mgdl: number, unit: WrappedUnit | undefined) =>
  convertToDisplayUnits(mgdl, appUnits(unit));

/** A value the API sent already in the story's unit (a "displayed" value), as text. */
export function shownText(value: number, unit: WrappedUnit | undefined): string {
  return displayGlucoseText(value, appUnits(unit));
}

/** A displayed value back on the mg/dL scale the formations use. */
export const shownToMgdl = (value: number, unit: WrappedUnit | undefined) =>
  isMgdl(unit) ? value : value * MGDL_PER_MMOL;

export function numberText(value: number, digits = 0): string {
  return value.toLocaleString(formatLocale(), {
    minimumFractionDigits: digits,
    maximumFractionDigits: digits,
  });
}

/** A height in metres as the story writes it: a tenth under 10 m, whole above. */
export const towerText = (metres: number) => numberText(metres, metres < 10 ? 1 : 0);

/** A number with up to `digits` places, no trailing zeros: "2.5", "2.25", "3". */
export function decimalText(value: number, digits: number): string {
  return value.toLocaleString(formatLocale(), { maximumFractionDigits: digits });
}

/** A large count in words: "37 million". */
export function compactText(value: number): string {
  return new Intl.NumberFormat(formatLocale(), {
    notation: "compact",
    compactDisplay: "long",
  }).format(value);
}

/** The story's clock: its own choice, else the viewer's time-format preference. */
export const storyHour12 = (story: WrappedStory) => story.hour12 ?? prefersHour12();

/** A minute of the day as a time: "03:10" or "3:10 AM". */
export function clockText(minute: number, hour12: boolean): string {
  const at = new Date(2000, 0, 1, Math.floor(minute / 60) % 24, minute % 60);
  return at.toLocaleTimeString(
    formatLocale(),
    hour12
      ? { hour: "numeric", minute: "2-digit", hour12: true }
      : { hour: "2-digit", minute: "2-digit", hourCycle: "h23" }
  );
}

/** An hour as an axis label: "06:00" or "6 AM". Hour 24 is the end of the day. */
export function hourText(hour: number, hour12: boolean): string {
  if (hour === 24 && !hour12) return "24:00";
  if (!hour12) return clockText(hour * 60, false);
  return new Date(2000, 0, 1, hour % 24).toLocaleTimeString(formatLocale(), {
    hour: "numeric",
    hour12: true,
  });
}

/** An ISO local date ("2026-03-14") at local midnight, with no zone shift. */
export function parseIsoDate(iso: string | undefined): Date {
  const [y, m, d] = (iso ?? "").slice(0, 10).split("-").map(Number);
  return new Date(y ?? 2000, (m ?? 1) - 1, d ?? 1);
}

/** An ISO local date and time with no offset ("2026-07-03T09:40:00"), read as written. */
export function parseLocalDateTime(iso: string | undefined): Date {
  const [date = "", time = "00:00"] = (iso ?? "").split("T");
  const [h, min] = time.split(":").map(Number);
  const day = parseIsoDate(date);
  day.setHours(h ?? 0, min ?? 0);
  return day;
}

export const minuteOfDay = (at: Date) => at.getHours() * 60 + at.getMinutes();

/** "Saturday, 14 March" in the viewer's regional format. */
export function weekdayDateText(at: Date): string {
  return at.toLocaleDateString(formatLocale(), { weekday: "long", month: "long", day: "numeric" });
}

/** "Sat 14 Mar", for chart labels. */
export function shortDayText(at: Date): string {
  return at.toLocaleDateString(formatLocale(), {
    weekday: "short",
    month: "short",
    day: "numeric",
  });
}

/** "14 March". */
export function dayMonthText(at: Date): string {
  return at.toLocaleDateString(formatLocale(), { month: "long", day: "numeric" });
}

/** "4 February 2025". */
export function dayMonthYearText(at: Date): string {
  return at.toLocaleDateString(formatLocale(), { year: "numeric", month: "long", day: "numeric" });
}

/** A month name; `month` is 1 to 12. */
export function monthText(month: number, width: "long" | "short" | "narrow" = "long"): string {
  return new Date(2000, month - 1, 1).toLocaleDateString(formatLocale(), { month: width });
}

/** A weekday name; `weekday` is ISO, 1 (Monday) to 7. 3 January 2000 is a Monday. */
export function weekdayText(weekday: number, width: "long" | "short" = "long"): string {
  return new Date(2000, 0, 2 + weekday).toLocaleDateString(formatLocale(), { weekday: width });
}

/** What a slide needs of the story around it. */
export function storyView(story: WrappedStory) {
  return {
    year: story.year ?? new Date().getFullYear(),
    unit: story.unit,
    unitLabel: unitLabel(story.unit),
    hour12: storyHour12(story),
    range: { low: story.rangeLowMgdl ?? 70, high: story.rangeHighMgdl ?? 180 },
    days: story.days ?? [],
    dotCount: story.dots?.length ?? 0,
  };
}

export type StoryView = ReturnType<typeof storyView>;

/** The date of day `day` of the window. */
export const dateOfDay = (view: StoryView, day: number | undefined) =>
  parseIsoDate(view.days[day ?? 0]?.date);

/** The first day with readings, when it comes after the year's first week: the story counts from it. */
export function dataSince(view: StoryView): Date | undefined {
  const first = view.days.findIndex((d) => (d.coverage ?? 0) > 0);
  return first >= 7 ? dateOfDay(view, first) : undefined;
}
