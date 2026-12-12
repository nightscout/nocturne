/**
 * Clock Builder Types and Constants
 *
 * This module contains all type definitions and configuration constants for the clock face builder
 * UI.
 */

import { isOneOf } from "#lib/utils/type-guards.js";
import {
  TrackerCategory,
  type ClockChartConfig,
  type ClockElement,
  type ClockSettings,
} from "#lib/api/index.js";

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
    defaultSize: 40,
    minSize: 8,
    maxSize: 500,
    defaultDynamicColor: true,
  },
  delta: {
    type: "delta",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
    defaultDynamicColor: true,
  },
  arrow: {
    type: "arrow",
    defaultSize: 25,
    minSize: 8,
    maxSize: 500,
    defaultDynamicColor: true,
  },
  age: {
    type: "age",
    defaultSize: 10,
    minSize: 8,
    maxSize: 500,
  },
  summary: {
    type: "summary",
    defaultSize: 12,
    minSize: 8,
    maxSize: 500,
    hasHoursOption: true,
  },
  forecast: {
    type: "forecast",
    defaultSize: 20,
    minSize: 8,
    maxSize: 500,
    hasMinutesAheadOption: true,
    defaultDynamicColor: true,
  },
  iob: {
    type: "iob",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
  },
  cob: {
    type: "cob",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
  },
  basal: {
    type: "basal",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
  },
  tracker: {
    type: "tracker",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
    hasTrackerOptions: true,
  },
  trackers: {
    type: "trackers",
    defaultSize: 12,
    minSize: 8,
    maxSize: 500,
    hasTrackersOptions: true,
  },
  time: {
    type: "time",
    defaultSize: 20,
    minSize: 8,
    maxSize: 500,
  },
  text: {
    type: "text",
    defaultSize: 14,
    minSize: 8,
    maxSize: 500,
    hasTextOptions: true,
  },
  chart: {
    type: "chart",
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

export type ElementGroupId = "glucose" | "loop" | "trackers" | "display";

export interface ElementGroup {
  id: ElementGroupId;
  types: ClockElementType[];
}

export const ELEMENT_GROUPS: ElementGroup[] = [
  {
    id: "glucose",
    types: ["sg", "delta", "arrow", "age", "summary", "forecast"],
  },
  {
    id: "loop",
    types: ["iob", "cob", "basal"],
  },
  { id: "trackers", types: ["tracker", "trackers"] },
  { id: "display", types: ["time", "text", "chart"] },
];

export type FontValue = (typeof FONT_VALUES)[number];

export const FONT_VALUES = ["system", "mono", "serif", "sans"] as const;

export type FontWeightValue = (typeof FONT_WEIGHT_VALUES)[number];

export const FONT_WEIGHT_VALUES = ["normal", "medium", "semibold", "bold"] as const;

/** `custom` is not a stored colour — it reveals the hex picker. */
export const CUSTOM_COLOR_OPTION = "custom";

export type ColorValue = (typeof COLOR_VALUES)[number];

export const COLOR_VALUES = ["dynamic", "muted", CUSTOM_COLOR_OPTION] as const;

export type VisibilityValue = (typeof VISIBILITY_VALUES)[number];

export const VISIBILITY_VALUES = ["always", "info", "warn", "hazard", "urgent"] as const;

export type TrackerShowValue = (typeof TRACKER_SHOW_VALUES)[number];

export const TRACKER_SHOW_VALUES = ["name", "icon", "remaining"] as const;

export const TRACKER_CATEGORIES: readonly TrackerCategory[] = [
  TrackerCategory.Sensor,
  TrackerCategory.Cannula,
  TrackerCategory.Pod,
  TrackerCategory.Reservoir,
  TrackerCategory.Battery,
  TrackerCategory.Consumable,
  TrackerCategory.Appointment,
  TrackerCategory.Reminder,
  TrackerCategory.Custom,
];

/**
 * A switch on a clock chart that turns a feature on or off. The legend is how the chart draws, not
 * a feature.
 */
export type ChartFeatureKey = Exclude<
  Extract<keyof ClockChartConfig, `show${string}`>,
  "showLegend"
>;

export const CHART_FEATURE_KEYS = [
  "showBolus",
  "showCarbs",
  "showIob",
  "showCob",
  "showBasal",
  "showPredictions",
  "showDeviceEvents",
  "showTrackers",
  "showAlarms",
] as const satisfies readonly ChartFeatureKey[];

/** The chart features the web draws that the server's chart read does not branch on. */
export const WEB_ONLY_CHART_FEATURES = ["showAlarms"] as const satisfies readonly ChartFeatureKey[];

/** Whether the web knows the chart feature a server names. */
export function isChartFeatureKey(key: string): key is ChartFeatureKey {
  return isOneOf(CHART_FEATURE_KEYS, key);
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
