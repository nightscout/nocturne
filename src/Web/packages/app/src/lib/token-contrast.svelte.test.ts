import { afterEach, describe, expect, it } from "vitest";
import { RANGE_PALETTE_CLASS, THEME_ROOT_CLASS } from "#lib/stores/appearance-store.svelte.js";

const RANGES = ["very-low", "low", "in-range", "high", "very-high"] as const;
const SURFACES = ["background", "card", "popover"] as const;

const root = document.documentElement;
const original = root.className;
afterEach(() => {
  root.className = original;
  document.body.replaceChildren();
});

/** The sRGB channels a custom property paints inside `host`, read off a canvas. */
function painted(property: string, host: Element): number[] {
  const probe = document.createElement("span");
  probe.style.color = `var(${property})`;
  host.append(probe);
  const context = document.createElement("canvas").getContext("2d")!;
  context.fillStyle = getComputedStyle(probe).color;
  context.fillRect(0, 0, 1, 1);
  probe.remove();
  return [...context.getImageData(0, 0, 1, 1).data].slice(0, 3);
}

function luminance(channels: number[]): number {
  const [r, g, b] = channels.map((channel) => {
    const s = channel / 255;
    return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(a: number[], b: number[]): number {
  const [light, dark] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (light + 0.05) / (dark + 0.05);
}

/** Puts the page in a theme, and returns the element the colour is on. */
function surfaceOf({ classes, island }: { classes: string; island: boolean }): Element {
  root.className = classes;
  const host = document.createElement("div");
  // A clock is a dark screen inside a page of any scheme.
  if (island) host.className = "dark";
  document.body.append(host);
  return host;
}

const themes = Object.entries(THEME_ROOT_CLASS).flatMap(([theme, className]) =>
  ["", RANGE_PALETTE_CLASS].flatMap((palette) =>
    (["light", "dark", "dark island"] as const).map((scheme) => ({
      name: `${theme}${palette && ", Clarity"}, ${scheme}`,
      classes: [className, palette, scheme === "dark" && "dark"].filter(Boolean).join(" "),
      island: scheme === "dark island",
    }))
  )
);

describe("a glucose range's colour as text", () => {
  it.each(themes)("reaches 4.5:1 on every surface: $name", (theme) => {
    const host = surfaceOf(theme);

    for (const range of RANGES) {
      const text = painted(`--glucose-${range}-text`, host);
      for (const surface of SURFACES) {
        expect(
          contrast(text, painted(`--${surface}`, host)),
          `${range} on ${surface}`
        ).toBeGreaterThanOrEqual(4.5);
      }
    }
  });

  it.each(themes)("tells very low from low: $name", (theme) => {
    const host = surfaceOf(theme);

    const [veryLow, low] = ["very-low", "low"].map((range) =>
      painted(`--glucose-${range}-text`, host)
    );
    expect(Math.hypot(...veryLow.map((channel, i) => channel - low[i]))).toBeGreaterThan(30);
  });

  it.each(themes.filter(({ classes }) => classes.includes(RANGE_PALETTE_CLASS)))(
    "tells very low from low without its hue: $name",
    (theme) => {
      const host = surfaceOf(theme);

      const [veryLow, low] = ["very-low", "low"].map((range) =>
        painted(`--glucose-${range}-text`, host)
      );
      expect(contrast(veryLow, low)).toBeGreaterThan(1.5);
    }
  );

  it("is Nightscout's own red in its theme", () => {
    root.className = THEME_ROOT_CLASS.nightscout!;
    expect(painted("--glucose-very-low-text", document.body)).toEqual([255, 0, 0]);
  });
});

describe("an HbA1c zone's colour as a line", () => {
  const ZONES = ["healthy", "target", "high", "very-high"] as const;

  it.each(themes)("reaches 3:1 on the page and a card, and differs by zone: $name", (theme) => {
    const host = surfaceOf(theme);
    const lines = ZONES.map((zone) => painted(`--ehba1c-zone-${zone}`, host));

    lines.forEach((line, i) => {
      for (const surface of ["background", "card"]) {
        expect(
          contrast(line, painted(`--${surface}`, host)),
          `${ZONES[i]} on ${surface}`
        ).toBeGreaterThanOrEqual(3);
      }
      for (const next of lines.slice(i + 1)) {
        expect(Math.hypot(...line.map((channel, c) => channel - next[c]))).toBeGreaterThan(50);
      }
    });
  });
});
