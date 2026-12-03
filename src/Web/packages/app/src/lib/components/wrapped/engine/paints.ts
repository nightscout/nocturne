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
  const entries = (Object.entries(PAINT_SOURCES) as [Paint, string | Rgb][]).map(([paint, source]) => [
    paint,
    typeof source === "string" ? read(style.getPropertyValue(source)) : source,
  ]);
  return Object.fromEntries(entries) as Record<Paint, Rgb>;
}
