import { PAINT_SOURCES, type Paint } from "./dot-field.svelte.js";
import type { Rgb } from "./field.js";

/**
 * The theme's colour for each paint, read from `host`'s computed style through a 1x1 canvas, so
 * any CSS colour syntax a token uses comes back as RGB. The dot field and the share cards both
 * read their paints here, so a card's dots match the story's.
 */
export function readPaints(host: Element): Record<Paint, Rgb> {
  const probe = document.createElement("canvas").getContext("2d", { willReadFrequently: true });
  const style = getComputedStyle(host);
  const read = (css: string): Rgb => {
    if (!probe) return [255, 255, 255];
    probe.clearRect(0, 0, 1, 1);
    probe.fillStyle = "#fff";
    probe.fillStyle = css.trim() || "#fff";
    probe.fillRect(0, 0, 1, 1);
    const [r, g, b] = probe.getImageData(0, 0, 1, 1).data;
    return [r ?? 255, g ?? 255, b ?? 255];
  };
  const paint = (source: string | Rgb): Rgb => (typeof source === "string" ? read(style.getPropertyValue(source)) : source);
  const s = PAINT_SOURCES;
  return {
    vlow: paint(s.vlow),
    low: paint(s.low),
    range: paint(s.range),
    high: paint(s.high),
    vhigh: paint(s.vhigh),
    insulin: paint(s.insulin),
    carbs: paint(s.carbs),
    basal: paint(s.basal),
    accent: paint(s.accent),
    white: paint(s.white),
    gold: paint(s.gold),
  };
}
