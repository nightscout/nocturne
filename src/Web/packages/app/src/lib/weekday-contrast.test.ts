import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

const themeCss = readFileSync(
  fileURLToPath(
    new URL("../../../ui/src/styles/nocturne-theme.css", import.meta.url)
  ),
  "utf8"
);

const WEEKDAYS = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"] as const;
const LIGHT_BACKGROUND = "#ffffff";
const MINIMUM_CONTRAST = 3;

function lightWeekdayToken(day: string): string {
  const root = themeCss.match(/^:root\s*\{([\s\S]*?)^\}/m)?.[1] ?? "";
  const hex = root.match(
    new RegExp(`--weekday-${day}:\\s*(#[0-9a-fA-F]{6})`)
  )?.[1];
  if (!hex) throw new Error(`--weekday-${day} is not a hex colour in :root`);
  return hex;
}

function luminance(hex: string): number {
  const channel = (offset: number) => {
    const value = parseInt(hex.slice(offset, offset + 2), 16) / 255;
    return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
  };
  return 0.2126 * channel(1) + 0.7152 * channel(3) + 0.0722 * channel(5);
}

function contrast(a: string, b: string): number {
  const [light, dark] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (light + 0.05) / (dark + 0.05);
}

describe("weekday colours on the light background", () => {
  it.each(WEEKDAYS)("%s reaches 3:1", (day) => {
    expect(
      contrast(lightWeekdayToken(day), LIGHT_BACKGROUND)
    ).toBeGreaterThanOrEqual(MINIMUM_CONTRAST);
  });
});
