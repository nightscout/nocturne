import { DashboardVisibility } from "@nocturne/api-client";
import type {
  ChartFeatureKey,
  ClockElementType,
  ElementGroupId,
  FontValue,
  FontWeightValue,
  ColorValue,
  TrackerShowValue,
} from "./types.js";

function elementNames(): Record<ClockElementType, string> {
  return {
    // @wc-include
    sg: "BG",
    delta: "Delta",
    arrow: "Arrow",
    age: "Age",
    summary: "Summary",
    forecast: "Forecast",
    // @wc-include
    iob: "IOB",
    // @wc-include
    cob: "COB",
    basal: "Basal",
    tracker: "Tracker",
    trackers: "Trackers",
    time: "Time",
    text: "Text",
    chart: "Chart",
  };
}

function elementDescriptions(): Record<ClockElementType, string> {
  return {
    sg: "Blood glucose",
    delta: "Change",
    arrow: "Trend",
    age: "Reading age",
    summary: "Time in range",
    forecast: "Predicted BG",
    iob: "Insulin on board",
    cob: "Carbs on board",
    basal: "Basal rate",
    tracker: "Single tracker",
    trackers: "All trackers",
    time: "Current time",
    text: "Custom text",
    chart: "Full glucose chart",
  };
}

function elementGroupNames(): Record<ElementGroupId, string> {
  return {
    glucose: "Glucose",
    loop: "Loop",
    trackers: "Trackers",
    display: "Display",
  };
}

function fontLabels(): Record<FontValue, string> {
  return {
    system: "System",
    mono: "Monospace",
    serif: "Serif",
    sans: "Sans-serif",
  };
}

function fontWeightLabels(): Record<FontWeightValue, string> {
  return {
    normal: "Normal",
    medium: "Medium",
    semibold: "Semibold",
    bold: "Bold",
  };
}

function colorLabels(): Record<ColorValue, string> {
  return {
    dynamic: "Dynamic (by glucose)",
    muted: "Muted",
    custom: "Custom",
  };
}

function visibilityLabels(): Record<DashboardVisibility, string> {
  return {
    [DashboardVisibility.Off]: "Never show",
    [DashboardVisibility.Always]: "Always show",
    [DashboardVisibility.Info]: "Info or higher",
    [DashboardVisibility.Warn]: "Warning or higher",
    [DashboardVisibility.Hazard]: "Hazard or higher",
    [DashboardVisibility.Urgent]: "Urgent only",
  };
}

function trackerShowLabels(): Record<TrackerShowValue, string> {
  return {
    name: "Name",
    icon: "Icon",
    remaining: "Time left",
  };
}

function chartFeatureLabels(): Record<ChartFeatureKey, string> {
  return {
    showBolus: "Bolus markers",
    showCarbs: "Carb markers",
    // @wc-include
    showIob: "IOB track",
    // @wc-include
    showCob: "COB track",
    showBasal: "Basal track",
    showPredictions: "Predictions",
    showDeviceEvents: "Device events",
    showTrackers: "Tracker markers",
    showAlarms: "Alarms",
  };
}

export function elementName(type: ClockElementType): string {
  return elementNames()[type];
}

export function elementDescription(type: ClockElementType): string {
  return elementDescriptions()[type];
}

export function elementGroupName(id: ElementGroupId): string {
  return elementGroupNames()[id];
}

export function fontLabel(value: FontValue): string {
  return fontLabels()[value];
}

export function fontWeightLabel(value: FontWeightValue): string {
  return fontWeightLabels()[value];
}

export function colorLabel(value: ColorValue): string {
  return colorLabels()[value];
}

export function visibilityLabel(value: DashboardVisibility): string {
  return visibilityLabels()[value];
}

export function trackerShowLabel(value: TrackerShowValue): string {
  return trackerShowLabels()[value];
}

export function chartFeatureLabel(key: ChartFeatureKey): string {
  return chartFeatureLabels()[key];
}
