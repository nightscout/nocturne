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

describe("the field of the current glucose", () => {
  const FIELDS = [...RANGES, "old", "none", "unset"] as const;
  const isLight = ({ classes, island }: { classes: string; island: boolean }) =>
    !island && !/\b(dark|nightscout-theme)\b/.test(classes);

  /** The lightness, chroma and hue of a colour expression, before sRGB limits it. */
  function oklch(color: string, host: Element): number[] {
    const probe = document.createElement("span");
    probe.style.color = `oklch(from ${color} l c h)`;
    host.append(probe);
    const values = /^oklch\(([\d.]+) ([\d.]+) ([\d.]+)\)$/.exec(getComputedStyle(probe).color);
    probe.remove();
    return values!.slice(1).map(Number);
  }

  it.each(themes)("reaches 4.5:1 with its text: $name", (theme) => {
    const host = surfaceOf(theme);

    for (const field of FIELDS) {
      const text = painted(`--glucose-field-${field}-foreground`, host);
      expect(
        contrast(text, painted(`--glucose-field-${field}`, host)),
        field
      ).toBeGreaterThanOrEqual(4.5);
    }
  });

  it.each(themes.filter(isLight))("is the range's own colour: $name", (theme) => {
    const host = surfaceOf(theme);

    for (const range of RANGES) {
      expect(painted(`--glucose-field-${range}`, host), range).toEqual(
        painted(`--glucose-${range}`, host)
      );
    }
  });

  it.for(themes.filter((theme) => !isLight(theme)))(
    "is a dark, less vivid grade of the range's colour: $name",
    async (theme, { annotate }) => {
      const host = surfaceOf(theme);
      const turns: string[] = [];

      for (const range of RANGES) {
        const [lightness, chroma, hue] = oklch(`var(--glucose-field-${range})`, host);
        const [rangeLightness, rangeChroma, rangeHue] = oklch(`var(--glucose-${range})`, host);
        // Clarity's very low is as dark as its field already.
        expect(lightness, range).toBeLessThanOrEqual(Math.min(0.46, rangeLightness));
        expect(chroma, range).toBeLessThan(rangeChroma);
        expect(hue, range).toBeCloseTo(rangeHue, 1);

        // sRGB has no dark yellow this vivid, so the browser clips it toward orange.
        const channels = painted(`--glucose-field-${range}`, host);
        const paintedHue = oklch(`rgb(${channels.join(" ")})`, host)[2];
        const turn = ((paintedHue - rangeHue + 540) % 360) - 180;
        expect(Math.abs(turn), range).toBeLessThan(20);
        turns.push(`${range} ${turn.toFixed(0)}`);
      }

      await annotate(`Degrees that sRGB turns the hue: ${turns.join(", ")}`);
    }
  );

  it.for(themes.filter(({ classes }) => classes.includes(RANGE_PALETTE_CLASS)))(
    "reports how far apart two ranges next to each other are: $name",
    async (theme, { annotate }) => {
      const host = surfaceOf(theme);
      const fields = RANGES.map((range) => painted(`--glucose-field-${range}`, host));

      const pairs = fields.slice(1).map((field, i) => {
        const distance = Math.hypot(...field.map((channel, c) => channel - fields[i][c]));
        expect(distance, `${RANGES[i]} and ${RANGES[i + 1]}`).toBeGreaterThan(20);
        return `${RANGES[i]} and ${RANGES[i + 1]} ${contrast(fields[i], field).toFixed(2)}:1, distance ${distance.toFixed(0)}`;
      });

      await annotate(pairs.join("; "));
    }
  );

  it.each([
    ["light", "", "E7000B F54A00 009689 6684FC DD003F DBDEE3 EEF0F4 182544"],
    ["dark", "dark", "920B10 982F00 00554D 2D3FA5 8E002C 2F3642 1E2532 233154"],
  ])("is the approved colour in the default theme: %s", (_, classes, approved) => {
    root.className = classes;

    const expected = approved.split(" ");
    FIELDS.forEach((field, i) => {
      const channels = expected[i].match(/../g)!.map((channel) => parseInt(channel, 16));
      painted(`--glucose-field-${field}`, document.body).forEach((channel, c) => {
        // One step of 255 is how the browser rounds a colour from outside sRGB.
        expect(Math.abs(channel - channels[c]), field).toBeLessThanOrEqual(1);
      });
    });
  });

  // The ring is that of every control, not one for a field, so this reports and sets no limit.
  it.for(themes)("reports the contrast of the focus ring: $name", async (theme, { annotate }) => {
    const host = surfaceOf(theme);
    expect(getComputedStyle(host).getPropertyValue("--ring")).not.toBe("");
    const ring = painted("--ring", host);

    const measured = FIELDS.map((field) => {
      const surface = painted(`--glucose-field-${field}`, host);
      // A control draws its border solid and the ring around it at half strength.
      const halo = ring.map((channel, c) => (channel + surface[c]) / 2);
      return `${field} ${contrast(ring, surface).toFixed(2)}:1 (halo ${contrast(halo, surface).toFixed(2)}:1)`;
    });

    await annotate(measured.join(", "));
  });
});
