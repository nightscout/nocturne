import { PumpModeState, StateSpanCategory, SystemEventType } from "@nocturne/api-client";
import { ChartSpanState, type ChartLabels } from "@nocturne/charts/core";
import { predictionsUnavailable } from "#lib/api/predictions-messages.svelte.js";
import {
  pumpModeLabel,
  stateSpanCategoryLabel,
} from "#lib/components/alerts/alert-labels.svelte.js";
import { labelFor } from "#lib/components/ui/enum-value.js";
import { getDeviceEventTypeLabel } from "#lib/constants/device-event-types.svelte.js";
import { isStringEnumMember } from "#lib/utils/type-guards.js";
import {
  basalCountedByBolusText,
  extendedBolusCountedWholeText,
  extendedPartInBasalText,
} from "#lib/utils/extended-bolus-text.svelte.js";
import { mealPeriodLabel } from "./meal-period-labels.svelte";

function systemEventTypeLabel(type: `${SystemEventType}`): string {
  const labels: Record<SystemEventType, string> = {
    [SystemEventType.Alarm]: "Alarm",
    [SystemEventType.Hazard]: "Hazard",
    [SystemEventType.Warning]: "Warning",
    [SystemEventType.Info]: "Information",
  };
  return labelFor(labels, type) ?? type;
}

/** Any state but these is the words of the span's source, shown as they came. */
export function chartSpanStateLabel(state: string): string {
  if (isStringEnumMember(PumpModeState, state)) return pumpModeLabel(state);
  // Stryker disable next-line ObjectLiteral: the English labels equal their keys, so only a translation tells them apart
  const labels: Record<Exclude<ChartSpanState, `${PumpModeState}`>, string> = {
    [ChartSpanState.Custom]: "Custom",
    [ChartSpanState.Nap]: "Nap",
    [ChartSpanState.Rest]: "Rest",
    [ChartSpanState.Unknown]: "Unknown",
  };
  return labelFor(labels, state) ?? state;
}

/**
 * Whether basal time with no known rate may have one that this viewer does not get. A schedule is
 * never shared, and the last 24 hours alone can lack a temp basal that began before them.
 */
export function basalMayBeHidden(viewer: {
  isShareHost?: boolean;
  limitTo24Hours?: boolean;
}): boolean {
  return !!viewer.isShareHost || !!viewer.limitTo24Hours;
}

/** What basal time with no known rate is called ({@link basalMayBeHidden}). */
export function noBasalScheduleLabel(mayBeHidden: boolean): string {
  return mayBeHidden ? "Basal not known" : "No basal schedule";
}

/**
 * The glucose chart's words in the viewer's language. Built per call so wuchale reads them in the
 * current locale. A template that opens on a value is extracted only when marked.
 */
export function glucoseChartLabels(basalHidden = false): ChartLabels {
  return {
    glucose: "Glucose",
    forecast: "Forecast",
    forecastEstimate: "Forecast (estimate)",
    bolus: "Bolus",
    carbs: "Carbs",
    iob: "IOB",
    cob: "COB",
    iobCob: "IOB/COB",
    basal: "Basal",
    autoBasal: "Auto basal",
    tempBasal: "Temp basal",
    extendedBolus: "Extended bolus",
    extendedBolusCountedWhole: extendedBolusCountedWholeText(),
    basalCountedByBolus: basalCountedByBolusText,
    extendedPartInBasal: extendedPartInBasalText(),
    scheduled: "Scheduled",
    scheduledBasal: "Scheduled basal",
    suspended: "Suspended",
    percent: "Percent",
    pumpMode: "Pump mode",
    mode: "Mode",
    override: "Override",
    overrides: "Overrides",
    temporaryTarget: "Temporary target",
    profile: "Profile",
    activity: "Activity",
    sleep: "Sleep",
    lastPumpSync: "Last pump sync",
    notReportedByPump: "Not reported by pump",
    noBasalSchedule: noBasalScheduleLabel(basalHidden),
    fingerstickBg: "Fingerstick BG",
    fluid: "Fluid",
    note: "Note",
    noteFrom: (author) => `Note from ${author}`,
    sensorError: "Sensor error",
    unsmoothed: "Unsmoothed",
    // @wc-include
    belowSensorRange: "LOW",
    // @wc-include
    aboveSensorRange: "HIGH",
    excludedFromStatistics: "Not used in statistics",
    inRange: "In range",
    veryHigh: "Very high",
    high: "High",
    low: "Low",
    veryLow: "Very low",
    sensor: "Sensor",
    site: "Site",
    reservoir: "Reservoir",
    battery: "Battery",
    loadingPredictions: "Loading predictions...",
    predictionsUnavailable: predictionsUnavailable(),
    unitsPerHour: "U/h",
    insulinUnits: "U",
    // @wc-include
    insulinAmount: (units) => `${units}U`,
    // @wc-include
    carbAmount: (grams) => `${grams}g`,
    // @wc-include
    fluidAmount: (milliliters) => `${milliliters} mL`,
    // @wc-include
    basalRate: (rate) => `${rate}U/h`,
    basalInjection: (units, insulinName) =>
      // @wc-include
      insulinName ? `${units}U ${insulinName}` : `${units}U basal injection`,
    rangeLimits: (low, high) => `Range limits ${low} / ${high}`,
    target: (range) => `Target ${range}`,
    alarms: (count) => `Alarms (${count})`,
    scheduledTrackers: (count) => `Scheduled (${count})`,
    mealPeriod: (period) => mealPeriodLabel(period) ?? period,
    deviceEvent: getDeviceEventTypeLabel,
    systemEvent: systemEventTypeLabel,
    spanCategory: (category) =>
      isStringEnumMember(StateSpanCategory, category) ? stateSpanCategoryLabel(category) : category,
    spanState: chartSpanStateLabel,
    // @wc-include
    spanStateAge: (state, age) => `${state}, ${age}`,
  };
}
