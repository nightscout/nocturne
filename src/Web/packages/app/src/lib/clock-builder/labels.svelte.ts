import { DashboardVisibility } from "@nocturne/api-client";
import type { ClockElement } from "#lib/api/index.js";
import { elementInfo } from "./types.js";
import type {
  ChartFeatureKey,
  ClockElementType,
  ElementGroupId,
  FontValue,
  FontWeightValue,
  ColorValue,
  TrackerShowValue,
} from "./types.js";

/** The name a clock starts with. */
export function newClockName(): string {
  return "New clock";
}

/** The label a new text element starts with. */
export function newTextElement(): string {
  return "Label";
}

export function backgroundImageRefused(): string {
  return "Enter an image address that starts with https://.";
}

function elementNames(): Record<ClockElementType, string> {
  return {
    sg: "Glucose",
    delta: "Change",
    arrow: "Trend arrow",
    age: "Reading age",
    summary: "Time in range",
    forecast: "Forecast",
    iob: "Insulin on board",
    cob: "Carbs on board",
    basal: "Basal rate",
    tracker: "One tracker",
    trackers: "All trackers",
    time: "Time",
    text: "Text",
    chart: "Glucose chart",
  };
}

/** What the canvas shows in place of an element with no value, where space is short. */
function shortElementNames(): Partial<Record<ClockElementType, string>> {
  return {
    // @wc-include
    sg: "BG",
    delta: "Delta",
    arrow: "Arrow",
    age: "Age",
    summary: "Summary",
    // @wc-include
    iob: "IOB",
    // @wc-include
    cob: "COB",
    basal: "Basal",
    tracker: "Tracker",
    trackers: "Trackers",
    chart: "Chart",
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
    showIob: "Insulin on board track",
    showCob: "Carbs on board track",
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

export function shortElementName(type: ClockElementType): string {
  return shortElementNames()[type] ?? elementName(type);
}

/** What names an element on the canvas, where a chart or an icon has no words of its own. */
export function canvasElementName(element: ClockElement): string {
  const info = elementInfo(element.type);
  const name = info ? elementName(info.type) : (element.type ?? "");
  return element.type === "text" && element.text ? `${name}: ${element.text}` : name;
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
