import type { V4SummaryResponse } from "@nocturne/api-client";
import {
  formatGlucoseValue,
  getUnitLabel,
  glucoseTileFill,
  glucoseTileVariant,
  isReadingStale,
  pastRangeText,
} from "@nocturne/ui/glucose";
import { paintGlucoseIcon } from "@nocturne/ui/glucose-icon";
import { relativeAge } from "@nocturne/ui/relative-time";
import { readingWithValue } from "../lib/reading";
import { readTileColours, type Display, type Settings } from "../lib/settings";

const ICON_SIZES = [16, 32] as const;

const DEFAULT_ICON = { 16: "icons/icon-128.png", 32: "icons/icon-128.png" };

function iconImage(size: number, text: string, fill: string, ink: string): ImageData {
  const canvas = new OffscreenCanvas(size, size);
  const ctx = canvas.getContext("2d");
  if (!ctx) throw new Error("No 2D context for the toolbar icon.");
  paintGlucoseIcon(ctx, { text, bgColor: fill, fgColor: ink, size, radius: (size * 6) / 32 });
  return ctx.getImageData(0, 0, size, size);
}

/**
 * Draws the reading as the toolbar icon, the tile the app's favicon draws. Until one of the
 * extension's pages has stored the theme's tile colours, the value goes on the badge instead. `now`
 * is the server's time.
 */
export async function showReading(
  summary: V4SummaryResponse,
  display: Display,
  settings: Settings,
  now: number
): Promise<void> {
  const reading = readingWithValue(summary);
  if (!settings.toolbarGlucose || !reading) {
    await showNoReading();
    return;
  }

  const word = pastRangeText(reading.outsideSensorRange);
  const text = word ?? String(formatGlucoseValue(reading.sgv, display.units));
  const shown = word ?? `${text} ${getUnitLabel(display.units)}`;
  const stale = isReadingStale(reading.mills, now, summary.staleAfterMills);
  const age = relativeAge(reading.mills, navigator.language, { now });
  await chrome.action.setTitle({ title: `Nocturne: ${shown}, ${age}` });

  const colours = await readTileColours();
  if (!colours) {
    await chrome.action.setIcon({ path: DEFAULT_ICON });
    await chrome.action.setBadgeText({ text });
    return;
  }

  const { fill } = glucoseTileFill(glucoseTileVariant(reading.status), {
    stale,
    disconnected: false,
  });
  const colour = colours[fill];
  await chrome.action.setBadgeText({ text: "" });
  await chrome.action.setIcon({
    imageData: Object.fromEntries(
      ICON_SIZES.map((size) => [size, iconImage(size, text, colour.fill, colour.ink)])
    ),
  });
}

/** The Nocturne icon, with what is missing in its tooltip. */
export async function showNoReading(title = "Nocturne"): Promise<void> {
  await chrome.action.setIcon({ path: DEFAULT_ICON });
  await chrome.action.setBadgeText({ text: "" });
  await chrome.action.setTitle({ title });
}
