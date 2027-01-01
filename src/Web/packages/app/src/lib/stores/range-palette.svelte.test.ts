import type {} from "@vitest/browser-playwright";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import {
  RANGE_PALETTE_CLASS,
  setGlucoseRangePalette,
  THEME_ROOT_CLASS,
} from "./appearance-store.svelte";

const CLARITY_FILLS = {
  "--glucose-very-low": "oklch(0.42 0.15 18)",
  "--glucose-low": "oklch(0.6 0.22 27)",
  "--glucose-high": "oklch(0.86 0.17 95)",
  "--glucose-very-high": "oklch(0.72 0.18 55)",
};
const CLARITY = {
  ...CLARITY_FILLS,
  "--glucose-very-low-foreground": "oklch(0.985 0.002 247.839)",
  "--glucose-low-foreground": "oklch(0.12 0.02 264)",
  "--glucose-high-foreground": "oklch(0.21 0.034 264.665)",
  "--glucose-very-high-foreground": "oklch(0.21 0.034 264.665)",
};
const TOKENS = [
  ...Object.keys(CLARITY),
  "--glucose-in-range",
  "--glucose-tight-range",
  "--glucose-in-range-foreground",
];

const surfaces = Object.entries(THEME_ROOT_CLASS).flatMap(([theme, className]) =>
  (["light", "dark", "dark island"] as const).map((scheme) => ({
    name: `${theme}, ${scheme}`,
    classes: [className, scheme === "dark" && "dark"].filter(Boolean).join(" "),
    island: scheme === "dark island",
  }))
);

const read = (surface: Element) => {
  const style = getComputedStyle(surface);
  return Object.fromEntries(TOKENS.map((token) => [token, style.getPropertyValue(token).trim()]));
};

describe("glucose range palette", () => {
  const root = document.documentElement;
  const original = root.className;
  let island: HTMLElement;

  beforeEach(() => {
    island = document.createElement("div");
    island.className = "dark";
    document.body.append(island);
  });

  afterEach(() => {
    setGlucoseRangePalette("theme");
    root.className = original;
    island.remove();
  });

  it.each(surfaces)(
    "clarity sets every colour out of range, and theme restores it: $name",
    (on) => {
      root.className = on.classes;
      const surface = on.island ? island : root;
      const own = read(surface);
      for (const [token, clarity] of Object.entries(CLARITY_FILLS))
        expect(own[token]).not.toBe(clarity);

      setGlucoseRangePalette("clarity");
      expect(root.classList.contains(RANGE_PALETTE_CLASS)).toBe(true);
      expect(read(surface)).toEqual({ ...own, ...CLARITY });

      setGlucoseRangePalette("theme");
      expect(read(surface)).toEqual(own);
    }
  );
});
