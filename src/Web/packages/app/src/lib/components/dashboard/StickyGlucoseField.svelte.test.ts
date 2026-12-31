import { render } from "vitest-browser-svelte";
import { cdp, page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import {
  glucoseFieldText,
  type GlucoseFieldState,
  type GlucoseFieldText,
} from "#lib/utils/glucose-field-text.svelte.js";
import GlucoseField from "./GlucoseField.svelte";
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
  "very high, rising fast": textOf(
    {
      value: 14.2 * 18,
      mills: now - 12 * MINUTE,
      status: GlucoseStatus.UrgentHigh,
      direction: "DoubleUp",
      bgDelta: 20,
    },
    { units: "mmol" }
  ),
  old: textOf({ mills: now - 26 * MINUTE }, { stale: true }),
  "days old": textOf({ mills: now - 3 * 24 * 60 * MINUTE }, { stale: true }),
  "no connection": textOf({}, { disconnected: true }),
  loading: textOf({ value: null, mills: undefined, status: undefined }, { loading: true }),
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
  root.style.overflowAnchor = "";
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
const barHeight = () => parseFloat(getComputedStyle(root).getPropertyValue("--glucose-bar-height"));
const stuckBottom = () => page.getByTestId("sticky").element().getBoundingClientRect().bottom;

describe("the bar", () => {
  it.each([
    [1440, 44, { chrome: 40 }],
    [390, 56, { columns: 1, menu: true }],
  ] as [number, number, Options][])(
    "is on a page %i px wide %i px high, and higher with large text",
    async (width, height, options) => {
      await page.viewport(width, 900);
      await mount(options);
      await scrollTo(900);
      expect(isBar()).toBe(true);
      expect(barHeight()).toBe(height);
      expect(stuckBottom()).toBeCloseTo((options.chrome ?? 0) + height, 0);

      root.style.fontSize = "200%";
      await vi.waitFor(() => expect(barHeight()).toBeGreaterThan(height));
      await painted();
      readable(STATES["in range"], options.chrome ?? 0);
      expect(stuckBottom()).toBeCloseTo((options.chrome ?? 0) + barHeight(), 0);
    }
  );

  it("is one line in a third of a narrow page, also for a fast change", async () => {
    await page.viewport(1024, 768);
    await mount({ sidebar: 256, state: "very high, rising fast" });
    await scrollTo(900);
    expect(barHeight()).toBe(44);
  });

  it("stays to the end of the page", async () => {
    await page.viewport(1440, 900);
    await mount();
    await scrollTo(root.scrollHeight);
    expect(stuckBottom()).toBeCloseTo(44, 0);
  });

  it("is there from the start on a low screen, and keeps the change on a phone on its side", async () => {
    await page.viewport(667, 375);
    const { rerender } = await mount({ columns: 1, menu: true });
    expect(isBar()).toBe(true);
    expect(field().offsetHeight).toBe(56);
    await expect.element(page.getByTestId("field-detail")).toBeVisible();

    await page.viewport(1024, 400);
    await rerender({ columns: 3, menu: false });
    await vi.waitFor(() => expect(barHeight()).toBe(44));
    expect(isBar()).toBe(true);
    await expect.element(page.getByTestId("field-detail")).not.toBeVisible();

    await page.viewport(1024, 768);
    await vi.waitFor(() => expect(isBar()).toBe(false));
  });

  it("follows a real scroll", async () => {
    await page.viewport(1440, 900);
    await mount({ sidebar: 256 });
    window.scrollTo({ top: 700, behavior: "smooth" });
    let steps = 0;
    while (!isBar() && steps++ < 200) {
      await painted();
      if (field().hasAttribute("data-moving")) readable(STATES["in range"], 0);
    }
    expect(isBar()).toBe(true);
  });

  it("shows a new reading, a new width and an old reading while it is on the way", async () => {
    await page.viewport(1440, 900);
    const { rerender } = await mount({ sidebar: 256 });
    await scrollTo(190);
    expect(field().hasAttribute("data-moving")).toBe(true);
    await rerender({ text: STATES.low });
    await painted();
    expect(field().dataset.tone).toBe("low");
    readable(STATES.low, 0);
    await rerender({ sidebar: 48 });
    await painted();
    readable(STATES.low, 0);
    await rerender({ text: STATES.old });
    await painted();
    readable(STATES.old, 0);
  });

  it("covers no control that gets the focus and no heading that the page jumps to", async () => {
    await page.viewport(1440, 600);
    await mount({ chrome: 40 });
    const top = (id: string) => document.getElementById(id)!.getBoundingClientRect().top;
    const control = page.getByTestId("control").element() as HTMLElement;
    // Under the bar, and then above the screen.
    for (const past of [20, 300]) {
      const y = control.getBoundingClientRect().top + scrollY - 40 - 44 + past;
      await scrollTo(y);
      control.focus();
      await painted();
      expect(control.getBoundingClientRect().top).toBeGreaterThanOrEqual(stuckBottom());
      control.blur();
    }
    document.getElementById("heading")!.scrollIntoView();
    await painted();
    expect(isBar()).toBe(true);
    expect(top("heading")).toBeGreaterThanOrEqual(stuckBottom());
  });

  it("moves with what comes and goes above it, with no scroll", async () => {
    await page.viewport(1440, 900);
    // The browser would keep the place in the page with a scroll of its own.
    root.style.overflowAnchor = "none";
    const { rerender } = await mount({ sidebar: 256 });
    await scrollTo(190);
    const high = parts("value")[0]!.getBoundingClientRect().height;
    for (const [chrome, notice] of [
      [40, 0],
      [40, 60],
      [0, 0],
    ] as const) {
      await rerender({ chrome, notice });
      await painted();
      expect(scrollY).toBe(190);
      readable(STATES["in range"], chrome);
      const now = parts("value")[0]!.getBoundingClientRect().height;
      if (notice) expect(now, "the field is less far under the top").toBeGreaterThan(high + 5);
      else expect(now).toBeCloseTo(high, 0);
    }
  });

  it.each([
    [1024, 400, 44],
    [667, 375, 56],
  ])("is what a low screen paints first, %i x %i px", async (width, height, bar) => {
    await page.viewport(width, height);
    const box = document.createElement("div");
    box.dataset.slot = "glucose-bar";
    document.body.append(box);
    root.toggleAttribute("data-low-screen", true);
    onTestFinished(() => {
      box.remove();
      root.removeAttribute("data-low-screen");
    });
    await render(
      GlucoseField,
      { text: STATES["in range"], announcement: "" },
      { baseElement: box }
    );
    expect(isBar()).toBe(false);
    expect(field().offsetHeight).toBe(bar);
    expect(field().contains(parts("title")[0]!) && parts("title")[0]!.offsetHeight).toBe(0);
  });

  it("keeps the control of a phone off a wide page", async () => {
    await page.viewport(1440, 900);
    await mount({ menu: true });
    await scrollTo(900);
    expect(barHeight()).toBe(44);
    expect(parts("leading")[0]!.getBoundingClientRect().width).toBe(0);
  });

  it("keeps what the page puts on it, and the strip beside it, from what is behind", async () => {
    await page.viewport(1440, 900);
    await mount({ sidebar: 256 });
    const dot = document.createElement("button");
    dot.className = "absolute top-1 right-1 z-50 size-3";
    page.getByTestId("sticky").element().append(dot);
    const at = (x: number, y: number) => document.elementFromPoint(x, y);
    const { left, top } = dot.getBoundingClientRect();
    expect(at(left + 6, top + 6)).toBe(dot);

    expect(at(300, 20)!.closest(".band")).toBeNull();
    await scrollTo(500);
    expect(at(300, 20)!.classList).toContain("band");
    expect(at(300, 60)!.closest("[data-testid=below]")).not.toBeNull();
  });

  it("leaves what is below it in reach", async () => {
    await page.viewport(1440, 900);
    await mount();
    const pressed = vi.fn();
    const control = page.getByTestId("control").element();
    control.classList.add("right-0");
    control.addEventListener("click", pressed);
    for (const y of [0, 250]) {
      await scrollTo(y);
      await userEvent.click(control);
    }
    expect(pressed).toHaveBeenCalledTimes(2);
  });

  it("has an icon beside the age while there is no connection", async () => {
    await page.viewport(1440, 900);
    await mount({ state: "no connection" });
    await scrollTo(900);
    expect(isBar()).toBe(true);
    expect(parts("age")[0]!.querySelector("svg")!.getBoundingClientRect().width).toBeGreaterThan(8);
    await expect.element(page.getByRole("img")).toHaveAccessibleName(/No connection/);
  });

  it("is a neutral color with a word for an old reading, and has a word for each range", async () => {
    await page.viewport(1440, 900);
    const { rerender } = await mount();
    await scrollTo(900);
    const words = new Set<string>();
    const colors = new Set<string>();
    for (const state of ["in range", "low", "HIGH", "old"] as const) {
      await rerender({ text: STATES[state] });
      await painted();
      words.add(parts("word")[0]!.textContent!.trim());
      colors.add(getComputedStyle(field()).backgroundColor);
    }
    expect(field().dataset.tone).toBe("old");
    expect(colors.size).toBe(4);
    expect(words).toEqual(new Set(["In range", "Low", "Very high", "Old reading"]));
  });

  it("leaves nothing behind on the page", async () => {
    const { unmount } = await mount();
    expect(root.style.scrollPaddingTop).not.toBe("");
    await unmount();
    expect(root.style.scrollPaddingTop).toBe("");
    expect(root.style.getPropertyValue("--glucose-bar-height")).toBe("");
  });
});
