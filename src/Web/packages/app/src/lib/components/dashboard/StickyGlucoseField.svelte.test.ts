import { render } from "vitest-browser-svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import {
  glucoseFieldText,
  type GlucoseFieldState,
  type GlucoseFieldText,
} from "#lib/utils/glucose-field-text.svelte.js";
import Harness from "./StickyGlucoseFieldHarness.test.svelte";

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
    battery: null,
    ...rest,
  });
}

const STATES = {
  "in range": textOf(),
  low: textOf({ value: 64, status: GlucoseStatus.Low, direction: "DoubleDown", bgDelta: -14 }),
  old: textOf({ mills: now - 26 * MINUTE }, { stale: true }),
  "days old": textOf({ mills: now - 3 * 24 * 60 * MINUTE }, { stale: true }),
  "no connection": textOf({}, { disconnected: true }),
  "no reading": textOf({ value: null, mills: undefined, status: undefined }),
  "not loaded": textOf({ value: null, mills: undefined, status: undefined, readFailed: true }),
  "range not known": textOf({ value: 14.2 * 18, status: undefined }, { units: "mmol" }),
  HIGH: textOf({
    value: 401,
    status: GlucoseStatus.UrgentHigh,
    outsideSensorRange: SensorRangeSide.Above,
  }),
} satisfies Record<string, GlucoseFieldText>;

const root = document.documentElement;
const field = () => document.querySelector<HTMLElement>('[data-slot="glucose-field"]')!;
const parts = (name: string) => [...field().querySelectorAll<HTMLElement>(`[data-part=${name}]`)];
const below = () => page.getByTestId("below").element();
const isBar = () => field().hasAttribute("data-bar");

const painted = () =>
  new Promise<void>((resolve) =>
    requestAnimationFrame(() => {
      const { port1, port2 } = new MessageChannel();
      port1.onmessage = () => resolve();
      port2.postMessage(null);
    })
  );

async function scrollTo(y: number) {
  window.scrollTo(0, y);
  await painted();
  await painted();
}

/** Scrolls and has the field follow, without the wait for a frame that a real scroll has. */
async function step(y: number) {
  window.scrollTo(0, y);
  vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) => {
    queueMicrotask(() => callback(0));
    return 1;
  });
  window.dispatchEvent(new Event("scroll"));
  vi.unstubAllGlobals();
  await Promise.resolve();
}

async function motion(value: "reduce" | "no-preference") {
  await cdp().send("Emulation.setEmulatedMedia", {
    features: [{ name: "prefers-reduced-motion", value }],
  });
}

const NAMES = ["leading", "value", "unit", "arrow", "word", "age"] as const;

/** Each part that is there is on the screen one time, can be read, and touches no other. */
function readable(text: GlucoseFieldText, chrome: number) {
  const box = field().getBoundingClientRect();
  const colored = document.querySelector<HTMLElement>("[data-testid=sticky]")!;
  const grown = parseFloat(getComputedStyle(field()).getPropertyValue("--grow")) || 0;
  const lower = colored.getBoundingClientRect().bottom;
  const there = NAMES.filter((name) => {
    if (name === "leading") return parts(name).length > 0;
    if (name === "value" || name === "word") return true;
    return text[name === "arrow" ? "direction" : name];
  });
  const seen = there.map((name) => {
    const found = parts(name).filter((part) => part.getBoundingClientRect().width > 0);
    expect(found, name).toHaveLength(1);
    const rect = found[0]!.getBoundingClientRect();
    expect(Number(getComputedStyle(found[0]!).opacity), `${name} shows`).toBeGreaterThanOrEqual(
      0.4
    );
    expect(rect.top, `${name} is below the top`).toBeGreaterThanOrEqual(chrome - 0.5);
    expect(rect.bottom, `${name} is above the lower edge`).toBeLessThanOrEqual(lower + 0.5);
    expect(rect.right, `${name} is in the field`).toBeLessThanOrEqual(box.right + 0.5);
    expect(rect.left, `${name} is on the color`).toBeGreaterThanOrEqual(box.left - grown);
    return { name, rect };
  });
  for (const [i, a] of seen.entries())
    for (const b of seen.slice(i + 1)) {
      const wide = Math.min(a.rect.right, b.rect.right) - Math.max(a.rect.left, b.rect.left);
      const high = Math.min(a.rect.bottom, b.rect.bottom) - Math.max(a.rect.top, b.rect.top);
      expect(Math.min(wide, high), `${a.name} touches ${b.name}`).toBeLessThanOrEqual(0.5);
    }
}

interface Options {
  state?: keyof typeof STATES;
  columns?: 1 | 3;
  sidebar?: number;
  chrome?: number;
  menu?: boolean;
}

async function mount({ state = "in range", ...options }: Options = {}) {
  window.scrollTo(0, 0);
  const screen = await render(Harness, { text: STATES[state], ...options });
  await document.fonts.ready;
  await painted();
  return screen;
}

/**
 * Scrolls past the field in steps of 8px, down and up, and checks each step. Answers how many sizes
 * the value had.
 */
async function steps(text: GlucoseFieldText, chrome = 0) {
  const height = root.scrollHeight;
  const place = below().getBoundingClientRect().top + scrollY;
  const end = 96 + field().offsetHeight + 60;
  const places = new Set<string>();
  const positions = Array.from({ length: Math.ceil(end / 8) + 1 }, (_, i) => i * 8);
  for (const y of [...positions, ...positions.toReversed()]) {
    await step(y);
    try {
      readable(text, chrome);
      places.add(parts("value")[0]!.getBoundingClientRect().height.toFixed(1));
      expect(root.scrollHeight, "the page keeps its height").toBe(height);
      expect(below().getBoundingClientRect().top + scrollY, "nothing jumps").toBeCloseTo(place, 0);
    } catch (error) {
      (error as Error).message = `at ${y}: ${(error as Error).message}`;
      throw error;
    }
  }
  return places.size;
}

beforeEach(() => motion("no-preference"));
afterEach(async () => {
  root.style.fontSize = "";
  window.scrollTo(0, 0);
  await cdp().send("Emulation.setEmulatedMedia", { features: [] });
});

const SCREENS = {
  "1440 px": [1440, 900, { columns: 3, sidebar: 256, chrome: 40 }],
  "1440 px, sidebar closed": [1440, 900, { columns: 3, sidebar: 48 }],
  "1024 px": [1024, 768, { columns: 3, sidebar: 256 }],
  "1024 px, sidebar closed": [1024, 768, { columns: 3, sidebar: 48 }],
  "768 px": [768, 1024, { columns: 1, sidebar: 256 }],
  "768 px, sidebar closed": [768, 1024, { columns: 3, sidebar: 48 }],
  "390 px": [390, 844, { columns: 1, menu: true }],
  "667 x 375 px": [667, 375, { columns: 1, menu: true }],
} satisfies Record<string, [number, number, Options]>;
type Screen = keyof typeof SCREENS;

describe("the field on scroll", () => {
  describe.each(Object.keys(SCREENS) as Screen[])("%s", (screen) => {
    const [width, height, options] = SCREENS[screen];
    const cases = (["no-preference", "reduce"] as const).flatMap((move) =>
      ([100, 200] as const).map((size) => ({ move, size }))
    );

    it.each(cases)(
      "shows one value, one range word and one age at each step: motion $move, text $size %",
      { timeout: 60_000 },
      async ({ move, size }) => {
        await page.viewport(width, height);
        await motion(move);
        root.style.fontSize = `${size}%`;
        const { rerender } = await mount(options);
        for (const [state, text] of Object.entries(STATES)) {
          await rerender({ text });
          await scrollTo(0);
          try {
            const sizes = await steps(text, "chrome" in options ? options.chrome : 0);
            if (move === "reduce") expect(sizes, "no part travels").toBeLessThanOrEqual(3);
            else if (size === 100 && height > 480 && ["in range", "low"].includes(state))
              expect(sizes, "the value shrinks on the way").toBeGreaterThan(8);
          } catch (error) {
            (error as Error).message = `${state}, ${(error as Error).message}`;
            throw error;
          }
        }
      }
    );
  });
});
void isBar;
void userEvent;
void onTestFinished;
