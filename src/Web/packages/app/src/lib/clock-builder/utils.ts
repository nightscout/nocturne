/**
 * Clock Builder Utility Functions
 *
 * This module contains helper functions for styling, color management, and other utilities used by
 * the clock face builder.
 */

import type {
  ClockElement,
  ClockFaceData,
  ClockSettings,
  TrackerDefinitionDto,
} from "#lib/api/index.js";
import { visibleTrackers } from "#lib/components/clock/clock-face-data.svelte.js";
import { TEXT_ELEMENT_TYPES, elementInfo, type InternalElement } from "./types";
import { DashboardVisibility, type GlucoseStatus } from "@nocturne/api-client";
import { getGlucoseStatusColor } from "#lib/utils/glucose-status.js";

export function storedVisibility(stored: string | undefined): DashboardVisibility {
  const lower = stored?.toLowerCase();
  return (
    Object.values(DashboardVisibility).find((v) => v.toLowerCase() === lower) ??
    DashboardVisibility.Always
  );
}

export const DEFAULT_ELEMENT_COLOR = "#ffffff";

/**
 * Named colours a face may carry, resolved to CSS the browser will accept. `dynamic` is resolved
 * separately because it needs the reading.
 */
const MUTED_ELEMENT_COLOR = "var(--muted-foreground)";
const NAMED_ELEMENT_COLORS = new Map([["muted", MUTED_ELEMENT_COLOR]]);

const HEX_COLOR = /^#(?:[0-9a-f]{3,4}|[0-9a-f]{6}|[0-9a-f]{8})$/i;

/** Font size an element renders at before the caller's scale. */
export function elementSize(element: ClockElement): number {
  return element.size || elementInfo(element.type)?.defaultSize || 20;
}

/** Whether the face is filled with the colour of the status, so that its text sits on that colour. */
export function isFilledByGlucose(
  settings: ClockSettings | undefined,
  status: GlucoseStatus | undefined
): boolean {
  return (
    !settings?.backgroundImage &&
    settings?.bgColor === true &&
    getGlucoseStatusColor(status) !== undefined
  );
}

/**
 * Background of a whole clock face. A face set to colour itself by glucose takes the colour of the
 * server's status for the reading, and `fallback` when the status names no range, rather than
 * painting the screen with a range nothing reported.
 */
export function clockBackgroundStyle(
  settings: ClockSettings | undefined,
  status: GlucoseStatus | undefined,
  fallback: string
): string {
  if (settings?.backgroundImage) {
    return `background-image: url(${settings.backgroundImage}); background-size: cover; background-position: center;`;
  }
  if (isFilledByGlucose(settings, status)) {
    return `background-color: ${getGlucoseStatusColor(status)};`;
  }
  return `background-color: ${fallback};`;
}

/** Get tracker name from definition ID */
export function getTrackerName(
  definitionId: string | undefined,
  trackerDefinitions: TrackerDefinitionDto[]
): string {
  if (!definitionId) return "Select tracker...";
  const def = trackerDefinitions.find((d) => d.id === definitionId);
  return def?.name ?? "Unknown";
}

/** Get tracker definition by ID */
export function getTrackerDefinition(
  definitionId: string | undefined,
  trackerDefinitions: TrackerDefinitionDto[]
): TrackerDefinitionDto | null {
  if (!definitionId) return null;
  return trackerDefinitions.find((d) => d.id === definitionId) ?? null;
}

/** Get font class from font option */
export function getFontClass(font: string | undefined): string {
  switch (font) {
    case "mono":
      return "font-mono";
    case "serif":
      return "font-serif";
    case "sans":
      return "font-sans";
    default:
      return "";
  }
}

/** Get font weight class from weight option */
export function getFontWeightClass(weight: string | undefined): string {
  switch (weight) {
    case "normal":
      return "font-normal";
    case "medium":
      return "font-medium";
    case "semibold":
      return "font-semibold";
    case "bold":
      return "font-bold";
    default:
      return "font-medium";
  }
}

/**
 * Get element text color from style. A dynamic element takes the colour of the server's status for
 * the reading, or its ink where the face is filled with that colour, and is muted when the status
 * names no range, as the dashboard's tile is. Anything that is neither a known token nor a hex
 * literal takes the default: emitting it raw would be a colour the browser discards, leaving the
 * element to inherit the page foreground.
 */
export function getElementColor(
  element: ClockElement,
  status: GlucoseStatus | undefined,
  filled: boolean
): string {
  const color = element.style?.color;
  if (color === "dynamic") {
    return getGlucoseStatusColor(status, filled ? "foreground" : "text") ?? MUTED_ELEMENT_COLOR;
  }
  if (!color) return DEFAULT_ELEMENT_COLOR;
  return NAMED_ELEMENT_COLORS.get(color) ?? (HEX_COLOR.test(color) ? color : DEFAULT_ELEMENT_COLOR);
}

/** Build custom CSS properties string from element.style.custom */
export function buildCustomCssString(element: ClockElement): string {
  const custom = element.style?.custom;
  if (!custom) return "";
  return Object.entries(custom)
    .map(([key, value]) => `${key}: ${value}`)
    .join("; ");
}

/**
 * Build inline style string from element.style (including custom properties). The builder preview
 * passes a smaller `scale` than the face it previews.
 */
export function buildStyleString(
  element: ClockElement,
  status: GlucoseStatus | undefined,
  scale: number,
  filled: boolean
): string {
  const style = element.style;
  const parts: string[] = [];

  parts.push(`font-size: ${elementSize(element) * scale}px`);
  parts.push(`color: ${getElementColor(element, status, filled)}`);
  parts.push(`opacity: ${style?.opacity ?? 1.0}`);

  const customCss = buildCustomCssString(element);
  if (customCss) {
    parts.push(customCss);
  }

  return parts.join("; ");
}

/** Check if element is a text-based element (uses unified text rendering) */
export function isTextElement(type: string): boolean {
  return TEXT_ELEMENT_TYPES.includes(type);
}

/**
 * Whether a tracker element shows nothing now: no running tracker it names, or none whose show time
 * at its visibility threshold has passed. The builder marks such an element with a dashed outline.
 */
export function isTrackerHiddenNow(
  element: InternalElement,
  data: ClockFaceData | null,
  now: number
): boolean {
  if (element.type !== "tracker" && element.type !== "trackers") return false;
  return visibleTrackers(element, data, now).length === 0;
}

/** Check if show option is checked for tracker elements */
export function isShowOptionChecked(show: string[] | undefined, option: string): boolean {
  return show?.includes(option) ?? false;
}

/** Check if category is checked for trackers element */
export function isCategoryChecked(categories: string[] | undefined, category: string): boolean {
  if (!categories || categories.length === 0) return true;
  return categories.includes(category);
}
