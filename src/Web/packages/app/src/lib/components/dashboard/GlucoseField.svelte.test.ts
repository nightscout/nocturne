import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import { RANGE_PALETTE_CLASS, THEME_ROOT_CLASS } from "#lib/stores/appearance-store.svelte.js";
import {
  glucoseFieldText,
  type GlucoseFieldState,
  type GlucoseFieldText,
  type GlucoseFieldTone,
} from "#lib/utils/glucose-field-text.svelte.js";
import { uploaderBattery } from "./uploader-battery.js";
import Harness from "./GlucoseFieldHarness.test.svelte";

const MINUTE = 60_000;
const now = Date.UTC(2026, 5, 14, 9, 30);

function textOf(
  glucose: Partial<GlucoseFieldState["glucose"]> = {},
  rest: Partial<Omit<GlucoseFieldState, "glucose">> = {}
): GlucoseFieldText {
  return glucoseFieldText({
    glucose: {
      value: 112,
      mills: now - 2 * MINUTE,
      status: GlucoseStatus.InRange,
      direction: "FortyFiveUp",
      bgDelta: 7,
      outsideSensorRange: undefined,
      readFailed: false,
      readRefused: false,
      ...glucose,
    },
    units: "mg/dl",
    loading: false,
    stale: false,
    disconnected: false,
    now,
    battery: uploaderBattery({
      level: 35,
      status: "ok",
      devices: { uploader: {} },
      min: { battery: 35 },
    }),
    ...rest,
  });
}

const noValue = { value: null, mills: undefined, status: undefined };
const STATES: Record<string, GlucoseFieldText> = {
  "very low": textOf({ status: GlucoseStatus.UrgentLow, direction: "DoubleDown" }),
  low: textOf({ status: GlucoseStatus.Low }),
  "in range": textOf(),
  high: textOf({ status: GlucoseStatus.High }),
  "very high": textOf({ status: GlucoseStatus.UrgentHigh }),
  old: textOf({ mills: now - 26 * MINUTE }, { stale: true }),
  "no reading": textOf(noValue),
  "not shared": textOf({ ...noValue, readRefused: true }),
  "not loaded": textOf({ ...noValue, readFailed: true }),
  "range not known": textOf({ status: undefined }),
  "no connection": textOf({}, { disconnected: true }),
  loading: textOf(noValue, { loading: true }),
};

const root = document.documentElement;
const original = root.className;
const field = () => document.querySelector<HTMLElement>('[data-slot="glucose-field"]')!;
const part = (name: string) => page.getByTestId(`field-${name}`);

beforeEach(() => page.viewport(1280, 800));
afterEach(() => {
  root.className = original;
  root.style.fontSize = "";
});

const nextFrame = () => new Promise((resolve) => requestAnimationFrame(resolve));

/** The channels a colour paints, read off a canvas. */
function painted(color: string): number[] {
  const context = document.createElement("canvas").getContext("2d")!;
  context.fillStyle = color;
  context.fillRect(0, 0, 1, 1);
  return [...context.getImageData(0, 0, 1, 1).data].slice(0, 3);
}

function contrast(a: string, b: string): number {
  const [light, dark] = [a, b]
    .map((color) => {
      const [r, g, blue] = painted(color).map((channel) => {
        const s = channel / 255;
        return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
      });
      return 0.2126 * r + 0.7152 * g + 0.0722 * blue;
    })
    .sort((x, y) => y - x);
  return (light + 0.05) / (dark + 0.05);
}

describe("GlucoseField", () => {
  it.each<[string, GlucoseFieldTone, string]>([
    ["very low", "very-low", "Very low"],
    ["low", "low", "Low"],
    ["in range", "in-range", "In range"],
    ["high", "high", "High"],
    ["very high", "very-high", "Very high"],
    ["old", "old", "Old reading"],
    ["no reading", "none", "No reading"],
    ["not shared", "none", "Glucose is not shared"],
    ["not loaded", "none", "Glucose could not be loaded"],
    ["range not known", "unset", "Range not known"],
  ])("wears the colour of %s and shows its word", async (state, tone, word) => {
    await render(Harness, { text: STATES[state]!, width: 380 });

    await expect.element(part("word")).toBeVisible();
    await expect.element(part("word")).toHaveTextContent(word);
    const token = getComputedStyle(root).getPropertyValue(`--glucose-field-${tone}`);
    expect(painted(getComputedStyle(field()).backgroundColor)).toEqual(painted(token));
  });

  it("shows the number, unit, arrow, change, age and battery of a current reading", async () => {
    await render(Harness, { text: STATES["in range"]!, width: 380 });

    await expect.element(part("value")).toHaveTextContent("112");
    await expect.element(part("unit")).toHaveTextContent("mg/dL");
    await expect.element(part("arrow")).toBeVisible();
    await expect.element(part("detail")).toHaveTextContent("rising slowly, +7");
    await expect.element(part("age")).toHaveTextContent("2 min ago");
    await expect.element(part("battery")).toHaveTextContent("35%");
    await expect.element(part("battery-low")).not.toBeInTheDocument();
  });

  it("shows an old reading with no arrow and no change", async () => {
    await render(Harness, { text: STATES.old!, width: 380 });

    await expect.element(part("value")).toHaveTextContent("112");
    await expect.element(part("age")).toMatchTextContent(/^26 min ago, at /);
    await expect.element(part("arrow")).not.toBeInTheDocument();
    await expect.element(part("detail")).not.toBeInTheDocument();
  });

  it.each(["no reading", "not shared", "not loaded"])(
    "shows a dash for %s, with no unit, arrow or age, and never 0",
    async (state) => {
      await render(Harness, { text: STATES[state]!, width: 380 });

      await expect.element(part("value")).toMatchTextContent(/^–$/);
      for (const absent of ["unit", "arrow", "age", "battery"])
        await expect.element(part(absent)).not.toBeInTheDocument();
      expect(field().textContent).not.toMatch(/\b0\b/);
    }
  );

  it("shows LOW with no number and no unit, and a shorter reason where it is narrow", async () => {
    const text = textOf({
      value: 39,
      status: GlucoseStatus.UrgentLow,
      outsideSensorRange: SensorRangeSide.Below,
    });
    const { rerender } = await render(Harness, { text, width: 380 });

    await expect.element(part("value")).toMatchTextContent(/^LOW$/);
    await expect.element(part("unit")).not.toBeInTheDocument();
    await expect.element(part("word")).toHaveTextContent("Very low");
    await expect.element(page.getByText("Below the sensor range")).toBeVisible();
    await expect.element(page.getByText("Sensor limit")).not.toBeVisible();

    await rerender({ width: 220 });
    await expect.element(page.getByText("Below the sensor range")).not.toBeVisible();
    await expect.element(page.getByText("Sensor limit")).toBeVisible();
  });

  it("keeps the colour of a reading while there is no connection, and says so in words", async () => {
    await render(Harness, { text: STATES["no connection"]!, width: 380 });

    expect(field().dataset.tone).toBe("in-range");
    await expect.element(part("connection")).toHaveTextContent("No connection");
    await expect.element(part("battery")).not.toBeInTheDocument();
    expect(part("age").element().querySelector("svg")).not.toBeNull();
  });

  it("marks a low battery with an icon in the colour of the text", async () => {
    const battery = uploaderBattery({
      level: 12,
      status: "urgent",
      devices: { uploader: {} },
      min: { battery: 12 },
    });
    await render(Harness, { text: textOf({}, { battery }), width: 380 });

    await expect.element(part("battery-low")).toBeVisible();
    expect(getComputedStyle(part("battery-low").element()).color).toBe(
      getComputedStyle(field()).color
    );
  });

  it("is one image to a screen reader, whose name has the range word and the age", async () => {
    await render(Harness, { text: STATES["in range"]!, width: 380 });

    expect(page.getByRole("img").elements()).toHaveLength(1);
    await expect
      .element(page.getByRole("img"))
      .toHaveAccessibleName(
        "Current glucose: 112 mg/dL, In range, rising slowly, +7, 2 min ago, Uploader battery 35%"
      );
    expect(page.getByRole("status").element().textContent).toBe("");
  });

  it("does not speak the reading it is opened with", async () => {
    const announcement = "112 mg/dL, trend rising slowly, In range";
    await render(Harness, { text: STATES["in range"]!, width: 380, announcement });
    for (let frame = 0; frame < 5; frame++) await nextFrame();
    expect(page.getByRole("status").element().textContent).toBe("");
  });

  it("speaks a new reading once, and not again when only its age changes", async () => {
    const { rerender } = await render(Harness, { text: STATES["in range"]!, width: 380 });
    const status = page.getByRole("status").element();
    // Frames, since the page's own timers are held.
    const settles = async (holds: () => boolean) => {
      for (let frame = 0; frame < 30 && !holds(); frame++) await nextFrame();
      expect(holds(), status.textContent!).toBe(true);
    };
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      void rerender({ announcement: "112 mg/dL, trend rising slowly, In range" });
      await settles(() => status.textContent === "112 mg/dL, trend rising slowly, In range");

      vi.advanceTimersByTime(11_000);
      await settles(() => status.textContent === "");

      void rerender({ text: textOf({ mills: now - 3 * MINUTE }) });
      await settles(() => part("age").element().textContent!.includes("3 min ago"));
      expect(status.textContent).toBe("");

      void rerender({ announcement: "118 mg/dL, trend rising slowly, In range" });
      await settles(() => status.textContent === "118 mg/dL, trend rising slowly, In range");
    } finally {
      vi.useRealTimers();
    }
  });

  it.each([
    ["phone", 390, 390, true],
    ["desktop", 1280, 380, true],
    ["phone without text-box", 390, 390, false],
    ["desktop without text-box", 1280, 380, false],
    ["the narrowest phone", 320, 320, true],
    ["a third of a narrow dashboard", 768, 224, true],
  ])("has the height of a reading in every state: %s", async (_, viewport, width, trims) => {
    await page.viewport(viewport, 800);
    const untrimmed = document.createElement("style");
    untrimmed.textContent = trims ? "" : "* { text-box: normal !important }";
    document.head.append(untrimmed);
    onTestFinished(() => untrimmed.remove());
    const { rerender } = await render(Harness, { text: STATES["in range"]!, width });
    await document.fonts.ready;
    const height = field().offsetHeight;

    const heights = { ...STATES, HIGH: textOf({ outsideSensorRange: SensorRangeSide.Above }) };
    for (const [state, text] of Object.entries(heights)) {
      // The words of the others can take a second line where the field is this narrow.
      if (width < 300 && !["loading", "no reading", "not shared", "HIGH"].includes(state)) continue;
      await rerender({ text });
      expect(Math.abs(field().offsetHeight - height), state).toBeLessThanOrEqual(1);
    }
  });
});

describe("the text of the field", () => {
  const LONG: Record<string, Partial<GlucoseFieldText>> = {
    "German, very high": {
      word: "Sehr hoch",
      detail: "extrem schnell steigend, +1,2",
      age: "vor 1 Std. 26 Min.",
    },
    "German, not loaded": {
      ...STATES["not loaded"],
      word: "Glukosewerte konnten nicht geladen werden",
      detail: "Benutzereinstellungen überprüfen",
    },
    "German, no connection": {
      disconnected: true,
      detail: "Veränderungsgeschwindigkeit unbekannt, +1,2",
      age: "vor 11 Min.",
    },
    "French, old": {
      ...STATES.old,
      word: "Ancienne mesure de glycémie",
      age: "il y a 1 h 26 min, à 19 h 18",
    },
    "French, HIGH": {
      value: "HIGH",
      unit: null,
      direction: "TripleUp",
      detail: "Au-dessus de la plage du capteur",
      age: "il y a 11 min",
    },
    "mmol/L": { value: "22,2", unit: "mmol/L", direction: "TripleUp" },
  };

  const cases = Object.keys(LONG).flatMap((name) =>
    [
      [320, 1],
      [320, 2],
      [390, 2],
      [220, 1],
    ].map(([width, scale]) => ({ name, width: width!, scale: scale! }))
  );

  it.each(cases)(
    "fits at $width px with text at $scale x: $name",
    async ({ name, width, scale }) => {
      // 220 px is a third of a narrow dashboard, which is a desktop layout.
      await page.viewport(width < 300 ? 768 : width, 1000);
      root.style.fontSize = `${16 * scale}px`;
      await render(Harness, { text: { ...STATES["very high"]!, ...LONG[name] }, width });
      await document.fonts.ready;

      const outer = field().getBoundingClientRect();
      const parts = [...field().querySelectorAll<HTMLElement>("[data-testid], .title")].filter(
        (el) => el.offsetParent !== null
      );
      for (const el of parts) {
        const range = document.createRange();
        range.selectNodeContents(el);
        for (const { left, right, bottom, width: drawn } of range.getClientRects()) {
          if (drawn === 0) continue;
          const what = `${el.dataset.testid}: ${el.textContent!.trim()}`;
          expect(left, what).toBeGreaterThanOrEqual(outer.left - 1);
          expect(right, what).toBeLessThanOrEqual(outer.right);
          expect(bottom, what).toBeLessThanOrEqual(outer.bottom);
        }
      }
      const sizeOf = (name: string) =>
        Number.parseFloat(getComputedStyle(part(name).element()).fontSize);
      expect(sizeOf("value")).toBeGreaterThan(sizeOf("word"));
      const [value, word, line] = ["value", "word", "age"].map((it) =>
        document.querySelector(`[data-testid=field-${it}]`)?.getBoundingClientRect()
      );
      expect(word!.top).toBeGreaterThan(value!.bottom);
      if (line) expect(line.top).toBeGreaterThan(word!.bottom);
    }
  );
});

describe("the focus ring on the field", () => {
  const themes = Object.entries(THEME_ROOT_CLASS).flatMap(([theme, className]) =>
    ["", RANGE_PALETTE_CLASS].flatMap((palette) =>
      ["light", "dark"].map((scheme) => ({
        name: `${theme}${palette && ", Clarity"}, ${scheme}`,
        classes: [className, palette, scheme === "dark" && "dark"].filter(Boolean).join(" "),
      }))
    )
  );

  it.each(themes)("has the colour of the text on every field: $name", async ({ classes }) => {
    await page.viewport(390, 800);
    root.className = classes;
    const { rerender } = await render(Harness, { text: STATES["in range"]!, width: 390 });
    const button = page.getByRole("button", { name: "Menu" }).element() as HTMLElement;
    button.style.transition = "none";
    button.focus({ focusVisible: true } as FocusOptions);

    for (const [state, text] of Object.entries(STATES)) {
      await rerender({ text });
      const { color, backgroundColor } = getComputedStyle(field());
      const ring = getComputedStyle(button).getPropertyValue("--tw-ring-color");
      expect(getComputedStyle(button).boxShadow, state).toContain("3px");
      expect(painted(ring), state).toEqual(painted(color));
      expect(contrast(ring, backgroundColor), state).toBeGreaterThanOrEqual(4.5);
    }
  });
});
