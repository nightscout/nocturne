import type { Rgb } from "./field.js";

/**
 * A colour the field resolves from the theme: the glucose bands, the record kinds, the chapter
 * accent, white and gold.
 */
export type Paint =
  | "vlow"
  | "low"
  | "range"
  | "high"
  | "vhigh"
  | "insulin"
  | "carbs"
  | "basal"
  | "accent"
  | "white"
  | "gold";

/** The CSS custom property each paint reads, or a fixed colour. */
export const PAINT_SOURCES: Record<Paint, string | Rgb> = {
  vlow: "--glucose-very-low",
  low: "--glucose-low",
  range: "--glucose-in-range",
  high: "--glucose-high",
  vhigh: "--glucose-very-high",
  insulin: "--insulin",
  carbs: "--carbs",
  basal: "--basal",
  accent: "--chapter-accent",
  white: [248, 250, 252],
  gold: [255, 210, 120],
};

/**
 * The theme's colour for each paint, read from `host`'s computed style through a 1x1 canvas, so any
 * CSS colour syntax a token uses comes back as RGB. The dot field and the share cards both read
 * their paints here, so a card's dots match the story's.
 *
 * `own` is what the dot field draws some paints in, as CSS colours, since forced colors take the
 * story's sky away. A card keeps its sky, and its paints.
 */
export function readPaints(
  host: Element,
  own: Partial<Record<"white" | "accent" | "gold", string>> = {}
): Record<Paint, Rgb> {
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
  const paint = (source: string | Rgb): Rgb =>
    typeof source === "string" ? read(style.getPropertyValue(source)) : source;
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
    accent: own.accent ? read(own.accent) : paint(s.accent),
    white: own.white ? read(own.white) : paint(s.white),
    gold: own.gold ? read(own.gold) : paint(s.gold),
  };
}
