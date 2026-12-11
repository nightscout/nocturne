import { readdirSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";

const UI_SRC = new URL("../../node_modules/@nocturne/ui/src/", import.meta.url);
const read = (path: string) => readFileSync(fileURLToPath(new URL(path, UI_SRC)), "utf8");

const WEEKDAYS = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"] as const;
const MINIMUM_CONTRAST = 3;

/** The declarations of the one rule whose whole selector is `selector`. */
function block(css: string, selector: string): string {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  const body = css.match(new RegExp(`^${escaped}\\s*\\{([\\s\\S]*?)^\\}`, "m"))?.[1];
  if (body === undefined) throw new Error(`no ${selector} rule`);
  return body;
}

const token = (declarations: string, name: string) =>
  declarations.match(new RegExp(`(?:^|[;{\\s])--${name}:\\s*([^;]+);`))?.[1].trim();

/** The weekday tokens every theme starts from. */
const baseWeekdays = block(read("styles/nocturne-theme.css"), ":root");

/**
 * Every light theme: the default, and each theme file whose light rule is `:root.<name>-theme`
 * alone. A theme that is always dark has no such rule.
 */
const lightThemes = [
  { name: "default", declarations: block(read("theme.css"), ":root") },
  ...readdirSync(fileURLToPath(new URL("styles/", UI_SRC)))
    .map((file) => file.match(/^(\w+)-theme\.css$/)?.[1])
    .filter((name): name is string => name !== undefined && name !== "nocturne")
    .flatMap((name) => {
      const css = read(`styles/${name}-theme.css`);
      return new RegExp(`^:root\\.${name}-theme\\s*\\{`, "m").test(css)
        ? [{ name, declarations: block(css, `:root.${name}-theme`) }]
        : [];
    }),
];

function linearFromHex(hex: string): [number, number, number] {
  const channel = (offset: number) => {
    const value = parseInt(hex.slice(offset, offset + 2), 16) / 255;
    return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
  };
  return [channel(1), channel(3), channel(5)];
}

/** OKLCH to linear sRGB, by the OKLab matrices. */
function linearFromOklch(lightness: number, chroma: number, hue: number): [number, number, number] {
  const a = chroma * Math.cos((hue * Math.PI) / 180);
  const b = chroma * Math.sin((hue * Math.PI) / 180);
  const l = (lightness + 0.3963377774 * a + 0.2158037573 * b) ** 3;
  const m = (lightness - 0.1055613458 * a - 0.0638541728 * b) ** 3;
  const s = (lightness - 0.0894841775 * a - 1.291485548 * b) ** 3;
  return [
    4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s,
    -1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s,
    -0.0041960863 * l - 0.7034186147 * m + 1.707614701 * s,
  ];
}

function luminance(colour: string): number {
  const oklch = colour.match(/^oklch\(\s*([\d.]+)\s+([\d.]+)\s+([\d.]+)\s*\)$/);
  const linear = oklch
    ? linearFromOklch(Number(oklch[1]), Number(oklch[2]), Number(oklch[3]))
    : /^#[0-9a-fA-F]{6}$/.test(colour)
      ? linearFromHex(colour)
      : undefined;
  if (!linear) throw new Error(`cannot read the colour ${colour}`);
  const [r, g, b] = linear.map((c) => Math.min(Math.max(c, 0), 1));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(a: string, b: string): number {
  const [light, dark] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (light + 0.05) / (dark + 0.05);
}

describe("weekday colours on each light theme's background", () => {
  it("reads a token by its own name, not one that ends with it", () => {
    expect(
      token("\n  --sidebar-background: #000000;\n  --background: #ffffff;", "background")
    ).toBe("#ffffff");
  });

  it("reads every light theme", () => {
    expect(lightThemes.map((theme) => theme.name).sort()).toEqual([
      "aaps",
      "classic",
      "default",
      "trio",
    ]);
  });

  describe.each(lightThemes)("$name", ({ declarations }) => {
    const background = token(declarations, "background");

    it.each(WEEKDAYS)("%s reaches 3:1", (day) => {
      const weekday =
        token(declarations, `weekday-${day}`) ?? token(baseWeekdays, `weekday-${day}`);
      expect(background).toBeDefined();
      expect(weekday).toBeDefined();
      expect(contrast(weekday!, background!)).toBeGreaterThanOrEqual(MINIMUM_CONTRAST);
    });
  });
});
