import { EventAnchorKind, type EventCohortDefinition, type EventMetrics } from "#lib/api/index.js";
import { bgDelta, bgLabel, formatList, time, weekdayLabel, bgText } from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";
import { estimated, shownGlucose } from "#lib/utils/shown-glucose.svelte.js";
import type { EventMetricKey, MetricKind } from "./event-response-view";
import { atMinute } from "./daily-profile-view";

/** Built per call so wuchale reads them in the current locale. */
export function anchorLabels(): Record<EventAnchorKind, string> {
  return {
    [EventAnchorKind.Meal]: "Meals",
    [EventAnchorKind.CorrectionBolus]: "Correction boluses",
    [EventAnchorKind.SensorStart]: "Sensor starts",
    [EventAnchorKind.ExerciseStart]: "Exercise starts",
    [EventAnchorKind.OverrideStart]: "Override starts",
    [EventAnchorKind.TemporaryTargetStart]: "Temporary target starts",
    [EventAnchorKind.UnannouncedRise]: "Unannounced rises",
    [EventAnchorKind.LowStart]: "Low starts",
    [EventAnchorKind.HighStart]: "High starts",
    [EventAnchorKind.SiteChange]: "Site changes",
    [EventAnchorKind.SleepStart]: "Sleep starts",
    [EventAnchorKind.Wake]: "Wake-ups",
    [EventAnchorKind.LowTreatment]: "Low treatments",
    [EventAnchorKind.AnyBolus]: "Boluses",
  };
}

export function anchorLabel(kind: EventAnchorKind | undefined): string {
  return kind ? anchorLabels()[kind] : "";
}

/**
 * A cohort as the response applied it, told from every other by its number and its filters as well
 * as its colour: "Cohort 1: Meals 05:00–10:00, 30–80 g, Pasta, Mon and Tue".
 *
 * @param foodName The name of a food by its id, where the catalogue is at hand.
 */
export function cohortLabel(
  cohort: EventCohortDefinition,
  foodName?: (id: string) => string | undefined
): string {
  let head = anchorLabel(cohort.anchor);
  if (cohort.fromMinute != null || cohort.toMinute != null) {
    const range = `${time(atMinute(cohort.fromMinute ?? 0))}–${time(atMinute(cohort.toMinute ?? 0))}`;
    // @wc-include
    // @wc-context: cohort-anchor-and-times
    head = `${head} ${range}`;
  }
  const filters = [head];
  if (cohort.minGrams != null && cohort.maxGrams != null)
    filters.push(`${cohort.minGrams}–${cohort.maxGrams} g`);
  else if (cohort.minGrams != null)
    // @wc-include
    filters.push(`at least ${cohort.minGrams} g`);
  else if (cohort.maxGrams != null)
    // @wc-include
    filters.push(`at most ${cohort.maxGrams} g`);
  const foods = cohort.foodIds ?? [];
  if (foods.length > 0)
    filters.push(
      (foods.length === 1 ? foodName?.(foods[0]) : undefined) ??
        plural(foods.length, ["# food", "# foods"])
    );
  if (cohort.foodCategory) filters.push(cohort.foodCategory);
  if ((cohort.daysOfWeek?.length ?? 0) > 0)
    filters.push(formatList((cohort.daysOfWeek ?? []).map((day) => weekdayLabel(day))));
  const described = formatList(filters, "unit");
  // @wc-include
  return `Cohort ${cohort.cohort}: ${described}`;
}

/** One event's anchor, in the event list. */
export function anchorEventLabel(kind: EventAnchorKind | undefined): string {
  switch (kind) {
    case EventAnchorKind.Meal:
      return "Meal";
    case EventAnchorKind.CorrectionBolus:
      return "Correction bolus";
    case EventAnchorKind.SensorStart:
      return "Sensor start";
    case EventAnchorKind.ExerciseStart:
      return "Exercise";
    case EventAnchorKind.OverrideStart:
      return "Override";
    case EventAnchorKind.TemporaryTargetStart:
      return "Temporary target";
    case EventAnchorKind.UnannouncedRise:
      return "Unannounced rise";
    case EventAnchorKind.LowStart:
      return "Low start";
    case EventAnchorKind.HighStart:
      return "High start";
    case EventAnchorKind.SiteChange:
      return "Site change";
    case EventAnchorKind.SleepStart:
      return "Sleep start";
    case EventAnchorKind.Wake:
      return "Wake-up";
    case EventAnchorKind.LowTreatment:
      return "Low treatment";
    case EventAnchorKind.AnyBolus:
      return "Bolus";
    default:
      return "";
  }
}

export interface MetricDefinition {
  key: EventMetricKey;
  label: string;
  kind: MetricKind;
  /** For a reading, the figure that says which side of the sensor's range it was past. */
  side?:
    | "startOutsideSensorRange"
    | "at2HoursOutsideSensorRange"
    | "at4HoursOutsideSensorRange"
    | "nadirOutsideSensorRange";
  /** For a change in glucose, the figure that says it is an estimate. */
  estimate?: "peakRiseIsEstimate" | "dropIsEstimate";
}

/**
 * Every figure of an event, in the order the table and the list show them.
 *
 * @param backToStartMgdl The response's band around the start glucose that counts as back to start.
 */
export function metricDefinitions(backToStartMgdl?: number): MetricDefinition[] {
  return [
    {
      key: "startGlucose",
      label: "Start glucose",
      kind: "glucose",
      side: "startOutsideSensorRange",
    },
    { key: "peakRise", label: "Peak rise", kind: "glucoseChange", estimate: "peakRiseIsEstimate" },
    { key: "minutesToPeak", label: "Time to peak", kind: "minutes" },
    {
      key: "glucoseAt2Hours",
      label: "Glucose at 2 h",
      kind: "glucose",
      side: "at2HoursOutsideSensorRange",
    },
    {
      key: "glucoseAt4Hours",
      label: "Glucose at 4 h",
      kind: "glucose",
      side: "at4HoursOutsideSensorRange",
    },
    {
      key: "minutesBackToStart",
      label:
        backToStartMgdl == null
          ? "Back to start"
          : `Back within ${bgText(backToStartMgdl)} ${bgLabel()} of start`,
      kind: "minutes",
    },
    { key: "drop", label: "Drop to window end", kind: "glucoseDrop", estimate: "dropIsEstimate" },
    { key: "nadir", label: "Lowest glucose", kind: "glucose", side: "nadirOutsideSensorRange" },
    { key: "minutesToNadir", label: "Time to lowest glucose", kind: "minutes" },
    { key: "totalInsulin", label: "Total insulin in window", kind: "units" },
    { key: "netInsulin", label: "Net insulin above schedule in window", kind: "units" },
    { key: "netInsulinFirst30", label: "Above schedule, first 30 min", kind: "units" },
    { key: "netInsulinFirst60", label: "Above schedule, first 60 min", kind: "units" },
    { key: "netInsulinFirst120", label: "Above schedule, first 2 h", kind: "units" },
    { key: "iobAtAnchor", label: "IOB at the event", kind: "units" },
    { key: "iobAtEnd", label: "IOB at window end", kind: "units" },
    { key: "gramsPerUnit", label: "Observed grams per unit", kind: "gramsPerUnit" },
    {
      key: "dropPerUnit",
      label: "Drop per unit above schedule",
      kind: "glucosePerUnit",
      estimate: "dropIsEstimate",
    },
  ];
}

/** Minutes from the event, signed, as the relative axis and its tooltip read them. */
export function relativeMinutes(minute: number): string {
  if (minute === 0) return "Event";
  return minute > 0 ? `+${minute} min` : `−${-minute} min`;
}

/** A figure in its kind's display units, unit included. */
export function formatMetric(kind: MetricKind, value: number | null | undefined): string {
  if (value == null) return "–";
  switch (kind) {
    case "glucose":
      return `${bgText(value)} ${bgLabel()}`;
    case "glucoseChange":
      return `${bgDelta(value)} ${bgLabel()}`;
    case "glucoseDrop":
      return `${bgDelta(value, false)} ${bgLabel()}`;
    case "minutes":
      return `${Math.round(value)} min`;
    case "units":
      return `${value.toFixed(2)} U`;
    case "gramsPerUnit":
      return `${value.toFixed(1)} g/U`;
    case "glucosePerUnit":
      return `${bgDelta(value, false)} ${bgLabel()}/U`;
  }
}

/** One event's figure: LOW or HIGH for a stand-in, and marked when it is a change taken from one. */
export function eventMetricText(
  metric: MetricDefinition,
  metrics: EventMetrics | undefined
): string {
  const value = metrics?.[metric.key];
  const side = metric.side && metrics?.[metric.side];
  if (value != null && side) return shownGlucose(value, side);
  return estimated(
    formatMetric(metric.kind, value),
    value != null && !!metric.estimate && metrics?.[metric.estimate]
  );
}

/** A whole-hour tick of the relative axis. */
export function relativeHours(minute: number): string {
  if (minute === 0) return "0";
  const hours = minute / 60;
  return hours > 0 ? `+${hours} h` : `−${-hours} h`;
}
