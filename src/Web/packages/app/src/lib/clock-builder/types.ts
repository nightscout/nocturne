/**
 * Clock Builder Types and Constants
 *
 * This module contains all type definitions and configuration constants for the clock face builder
 * UI.
 */

import type { ClockChartConfig, ClockElement, ClockSettings } from "#lib/api/index.js";

// Element type for the clock face builder
export type ClockElementType =
  | "sg"
  | "delta"
  | "arrow"
  | "age"
  | "summary"
  | "forecast"
  | "iob"
  | "cob"
  | "basal"
  | "tracker"
  | "trackers"
  | "time"
  | "text"
  | "chart";

// Text-based element types (use unified text rendering)
export const TEXT_ELEMENT_TYPES: string[] = [
  "sg",
  "delta",
  "arrow",
  "age",
  "time",
  "iob",
  "cob",
  "basal",
  "forecast",
  "summary",
  "text",
  "tracker",
  "trackers",
];

// Element info for the builder palette
export interface ElementInfo {
  type: ClockElementType;
  name: string;
  description: string;
  defaultSize: number;
  minSize: number;
  maxSize: number;
  hasHoursOption?: boolean;
  hasMinutesAheadOption?: boolean;
  hasTrackerOptions?: boolean;
  hasTrackersOptions?: boolean;
  hasTextOptions?: boolean;
  hasChartOptions?: boolean;
  defaultDynamicColor?: boolean;
}

export const ELEMENT_INFO: Record<ClockElementType, ElementInfo> = {
  sg: {
    type: "sg",
    name: "BG",
    description: "Blood glucose",
    defaultSize: 40,
    minSize: 8,
    maxSize: 500,
    defaultDynamicColor: true,
  },
  delta: {
    type: "delta",
    name: "Delta",
    description: "Change",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
    defaultDynamicColor: true,
  },
  arrow: {
    type: "arrow",
    name: "Arrow",
    description: "Trend",
    defaultSize: 25,
    minSize: 8,
    maxSize: 500,
    defaultDynamicColor: true,
  },
  age: {
    type: "age",
    name: "Age",
    description: "Reading age",
    defaultSize: 10,
    minSize: 8,
    maxSize: 500,
  },
  summary: {
    type: "summary",
    name: "Summary",
    description: "Time in range",
    defaultSize: 12,
    minSize: 8,
    maxSize: 500,
    hasHoursOption: true,
  },
  forecast: {
    type: "forecast",
    name: "Forecast",
    description: "Predicted BG",
    defaultSize: 20,
    minSize: 8,
    maxSize: 500,
    hasMinutesAheadOption: true,
    defaultDynamicColor: true,
  },
  iob: {
    type: "iob",
    name: "IOB",
    description: "Insulin on board",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
  },
  cob: {
    type: "cob",
    name: "COB",
    description: "Carbs on board",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
  },
  basal: {
    type: "basal",
    name: "Basal",
    description: "Basal rate",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
  },
  tracker: {
    type: "tracker",
    name: "Tracker",
    description: "Single tracker",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
    hasTrackerOptions: true,
  },
  trackers: {
    type: "trackers",
    name: "Trackers",
    description: "All trackers",
    defaultSize: 12,
    minSize: 8,
    maxSize: 500,
    hasTrackersOptions: true,
  },
  time: {
    type: "time",
    name: "Time",
    description: "Current time",
    defaultSize: 20,
    minSize: 8,
    maxSize: 500,
  },
  text: {
    type: "text",
    name: "Text",
    description: "Custom text",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
    hasTextOptions: true,
  },
  chart: {
    type: "chart",
    name: "Chart",
    description: "Full glucose chart",
    defaultSize: 200,
    minSize: 50,
    maxSize: 1000,
    hasChartOptions: true,
    hasHoursOption: true,
  },
};

const ELEMENT_INFO_BY_TYPE: ReadonlyMap<string, ElementInfo> = new Map(
  Object.entries(ELEMENT_INFO)
);

/** Palette entry for a stored element type, which the API models as a bare string. */
export function elementInfo(type: string | undefined): ElementInfo | undefined {
  return type === undefined ? undefined : ELEMENT_INFO_BY_TYPE.get(type);
}

export interface ElementGroup {
  name: string;
  types: ClockElementType[];
}

export const ELEMENT_GROUPS: ElementGroup[] = [
  {
    name: "Glucose",
    types: ["sg", "delta", "arrow", "age", "summary", "forecast"],
  },
  {
    name: "Loop",
    types: ["iob", "cob", "basal"],
  },
  { name: "Trackers", types: ["tracker", "trackers"] },
  { name: "Display", types: ["time", "text", "chart"] },
];

export interface SelectOption {
  value: string;
  label: string;
}

export const FONT_OPTIONS: SelectOption[] = [
  { value: "system", label: "System" },
  { value: "mono", label: "Monospace" },
  { value: "serif", label: "Serif" },
  { value: "sans", label: "Sans-serif" },
];

export const FONT_WEIGHT_OPTIONS: SelectOption[] = [
  { value: "normal", label: "Normal" },
  { value: "medium", label: "Medium" },
  { value: "semibold", label: "Semibold" },
  { value: "bold", label: "Bold" },
];

/** `custom` is not a stored colour — it reveals the hex picker. */
export const CUSTOM_COLOR_OPTION = "custom";

export const COLOR_OPTIONS: SelectOption[] = [
  { value: "dynamic", label: "Dynamic (by glucose)" },
  { value: "muted", label: "Muted" },
  { value: CUSTOM_COLOR_OPTION, label: "Custom" },
];

export const VISIBILITY_OPTIONS: SelectOption[] = [
  { value: "always", label: "Always show" },
  { value: "info", label: "Info or higher" },
  { value: "warn", label: "Warning or higher" },
  { value: "hazard", label: "Hazard or higher" },
  { value: "urgent", label: "Urgent only" },
];

export const TRACKER_SHOW_OPTIONS: SelectOption[] = [
  { value: "name", label: "Name" },
  { value: "icon", label: "Icon" },
  { value: "remaining", label: "Time left" },
];

export const TRACKER_CATEGORIES = [
  "Sensor",
  "Cannula",
  "Pod",
  "Reservoir",
  "Battery",
  "Consumable",
  "Appointment",
  "Reminder",
  "Custom",
] as const;

export type TrackerCategory = (typeof TRACKER_CATEGORIES)[number];

/**
 * A switch on a clock chart that turns a feature on or off. The legend is how the chart draws, not
 * a feature.
 */
export type ChartFeatureKey = Exclude<
  Extract<keyof ClockChartConfig, `show${string}`>,
  "showLegend"
>;

/** How a chart feature the server lists reads in the editor. */
export const CHART_FEATURE_LABELS: Record<ChartFeatureKey, string> = {
  showBolus: "Bolus markers",
  showCarbs: "Carb markers",
  showIob: "IOB track",
  showCob: "COB track",
  showBasal: "Basal track",
  showPredictions: "Predictions",
  showDeviceEvents: "Device events",
  showTrackers: "Tracker markers",
  showAlarms: "Alarms",
};

/** Whether a chart feature is on when a face does not set it. */
export const CHART_FEATURE_DEFAULTS: Partial<Record<ChartFeatureKey, boolean>> = {
  showBolus: true,
  showCarbs: true,
};

/** The chart features the web draws that the server's chart read does not branch on. */
export const WEB_ONLY_CHART_FEATURES = ["showAlarms"] as const satisfies readonly ChartFeatureKey[];

/** Whether the web knows the chart feature a server names. */
export function isChartFeatureKey(key: string): key is ChartFeatureKey {
  return Object.hasOwn(CHART_FEATURE_LABELS, key);
}

// Internal types with IDs for the builder
export interface InternalElement extends ClockElement {
  _id: string;
}

export interface InternalRow {
  _id: string;
  elements: InternalElement[];
}

export interface InternalConfig {
  rows: InternalRow[];
  settings: ClockSettings;
}

// Drag state for element reordering
export interface DragState {
  rowIndex: number;
  elementIndex: number;
  element: InternalElement;
}
