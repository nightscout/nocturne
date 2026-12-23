/**
 * The API's chart enums as string unions. The app's generated enums are assignable to these, so a
 * member the API adds and these lack fails the app's type check rather than drawing wrong.
 */

export const BasalDeliveryOrigin = {
  Algorithm: "Algorithm",
  Scheduled: "Scheduled",
  Manual: "Manual",
  ExtendedBolus: "ExtendedBolus",
  Suspended: "Suspended",
  Inferred: "Inferred",
  /** No rate is known: a gap in the basal series, not a delivery. */
  Unknown: "Unknown",
} as const;
export type BasalDeliveryOrigin = (typeof BasalDeliveryOrigin)[keyof typeof BasalDeliveryOrigin];

export const MissingTherapySetting = {
  InsulinActionTime: "insulin_action_time",
  CarbRatio: "carb_ratio",
  AbsorptionRate: "absorption_rate",
  Sensitivity: "sensitivity",
  BasalSchedule: "basal_schedule",
  Targets: "targets",
} as const;
export type MissingTherapySetting =
  (typeof MissingTherapySetting)[keyof typeof MissingTherapySetting];

export const BolusType2 = {
  Bolus: "Bolus",
  MealBolus: "MealBolus",
  CorrectionBolus: "CorrectionBolus",
  SnackBolus: "SnackBolus",
  BolusWizard: "BolusWizard",
  ComboBolus: "ComboBolus",
  Smb: "Smb",
  AutomaticBolus: "AutomaticBolus",
} as const;
export type BolusType2 = (typeof BolusType2)[keyof typeof BolusType2];

export const SystemEventType = {
  Alarm: "Alarm",
  Hazard: "Hazard",
  Warning: "Warning",
  Info: "Info",
} as const;
export type SystemEventType = (typeof SystemEventType)[keyof typeof SystemEventType];

export const SystemEventCategory = {
  Pump: "Pump",
  Cgm: "Cgm",
  Connectivity: "Connectivity",
} as const;
export type SystemEventCategory = (typeof SystemEventCategory)[keyof typeof SystemEventCategory];

export const DeviceEventType = {
  SensorStart: "SensorStart",
  SensorChange: "SensorChange",
  SensorStop: "SensorStop",
  SiteChange: "SiteChange",
  InsulinChange: "InsulinChange",
  PumpBatteryChange: "PumpBatteryChange",
  PodChange: "PodChange",
  ReservoirChange: "ReservoirChange",
  CannulaChange: "CannulaChange",
  TransmitterSensorInsert: "TransmitterSensorInsert",
  PodActivated: "PodActivated",
  PodDeactivated: "PodDeactivated",
  PumpSuspend: "PumpSuspend",
  PumpResume: "PumpResume",
  Priming: "Priming",
  TubePriming: "TubePriming",
  NeedlePriming: "NeedlePriming",
  Rewind: "Rewind",
  DateChanged: "DateChanged",
  TimeChanged: "TimeChanged",
  BolusMaxChanged: "BolusMaxChanged",
  BasalMaxChanged: "BasalMaxChanged",
  ProfileSwitch: "ProfileSwitch",
  Unknown: "Unknown",
} as const;
export type DeviceEventType = (typeof DeviceEventType)[keyof typeof DeviceEventType];

export const LegacyConsumableKind = {
  Sensor: "Sensor",
  Site: "Site",
  Reservoir: "Reservoir",
  PumpBattery: "PumpBattery",
} as const;
export type LegacyConsumableKind = (typeof LegacyConsumableKind)[keyof typeof LegacyConsumableKind];

export const TrackerCategory = {
  Consumable: "Consumable",
  Reservoir: "Reservoir",
  Appointment: "Appointment",
  Reminder: "Reminder",
  Custom: "Custom",
  Sensor: "Sensor",
  Cannula: "Cannula",
  Battery: "Battery",
  Pod: "Pod",
} as const;
export type TrackerCategory = (typeof TrackerCategory)[keyof typeof TrackerCategory];

export const StateSpanCategory = {
  PumpMode: "PumpMode",
  PumpConnectivity: "PumpConnectivity",
  Override: "Override",
  Profile: "Profile",
  Exercise: "Exercise",
  Illness: "Illness",
  Travel: "Travel",
  DataExclusion: "DataExclusion",
  TemporaryTarget: "TemporaryTarget",
  Motion: "Motion",
  LoopSuspension: "LoopSuspension",
} as const;
export type StateSpanCategory = (typeof StateSpanCategory)[keyof typeof StateSpanCategory];

export const ChartSpanKind = {
  StateSpan: "StateSpan",
  Sleep: "Sleep",
} as const;
export type ChartSpanKind = (typeof ChartSpanKind)[keyof typeof ChartSpanKind];

export const MealPeriod = {
  Breakfast: "Breakfast",
  Lunch: "Lunch",
  Snack: "Snack",
  Dinner: "Dinner",
  LateNight: "LateNight",
} as const;
export type MealPeriod = (typeof MealPeriod)[keyof typeof MealPeriod];

export const PumpModeState = {
  Automatic: "Automatic",
  Limited: "Limited",
  Manual: "Manual",
  Boost: "Boost",
  EaseOff: "EaseOff",
  Sleep: "Sleep",
  Exercise: "Exercise",
  Liberty: "Liberty",
  Suspended: "Suspended",
  Off: "Off",
} as const;
export type PumpModeState = (typeof PumpModeState)[keyof typeof PumpModeState];

/**
 * The states the server names a drawn span with: a pump mode, an override's, or a sleep session's.
 * A span may also carry its source's own words.
 */
export const ChartSpanState = {
  ...PumpModeState,
  Custom: "Custom",
  Nap: "Nap",
  Rest: "Rest",
  Unknown: "Unknown",
} as const;
export type ChartSpanState = (typeof ChartSpanState)[keyof typeof ChartSpanState];

/** How a chart draws predictions: a cone over every curve, every curve as a line, or one curve. */
export const PredictionDisplayMode = {
  Cone: "cone",
  Lines: "lines",
  Main: "main",
  Iob: "iob",
  Zt: "zt",
  Uam: "uam",
  Cob: "cob",
} as const;
export type PredictionDisplayMode =
  (typeof PredictionDisplayMode)[keyof typeof PredictionDisplayMode];

/**
 * How a chart colours its glucose line or points. `single` is a fixed colour the caller gives;
 * `threshold` is the discrete range palette; `continuous` blends between anchors: the oklch
 * spectrum in `colors.ts` for the theme palette, the range palette's colours for the distinct one.
 */
export const LineColorMode = {
  Continuous: "continuous",
  Threshold: "threshold",
  Single: "single",
} as const;
export type LineColorMode = (typeof LineColorMode)[keyof typeof LineColorMode];

/** How a chart fills the area under its glucose line. */
export const AreaMode = {
  Off: "off",
  Full: "full",
  Baseline: "baseline",
  Deviation: "deviation",
} as const;
export type AreaMode = (typeof AreaMode)[keyof typeof AreaMode];

/**
 * The API's `ChartColor` values: each names the CSS custom property `themes/nocturne.css` or the
 * host defines.
 */
export const CHART_COLORS = [
  "glucose-very-low",
  "glucose-low",
  "glucose-in-range",
  "glucose-high",
  "glucose-very-high",
  "insulin-bolus",
  "insulin-basal",
  "insulin-temp-basal",
  "insulin-extended-bolus",
  "insulin-scheduled-basal",
  "insulin-basal-unknown",
  "carbs",
  "pump-mode-automatic",
  "pump-mode-limited",
  "pump-mode-manual",
  "pump-mode-boost",
  "pump-mode-ease-off",
  "pump-mode-sleep",
  "pump-mode-exercise",
  "pump-mode-suspended",
  "pump-mode-off",
  "pump-mode-liberty",
  "system-event-alarm",
  "system-event-hazard",
  "system-event-warning",
  "system-event-info",
  "activity-sleep",
  "activity-exercise",
  "activity-illness",
  "activity-travel",
  "tracker-sensor",
  "tracker-cannula",
  "tracker-pod",
  "tracker-reservoir",
  "tracker-battery",
  "tracker-consumable",
  "tracker-appointment",
  "tracker-reminder",
  "tracker-custom",
  "heart-rate",
  "steps",
  "chart-1",
  "chart-2",
  "chart-3",
  "chart-4",
  "chart-5",
  "muted-foreground",
  "primary",
] as const;
export type ChartColor = (typeof CHART_COLORS)[number];

const chartColors: ReadonlySet<string> = new Set(CHART_COLORS);

/** Whether a value from the API is one of the theme colours, so it may name a CSS custom property. */
export function isChartColor(value: unknown): value is ChartColor {
  return typeof value === "string" && chartColors.has(value);
}
