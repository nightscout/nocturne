import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { WrappedDay } from "@nocturne/api-client";
import { motion } from "#lib/test-stubs/reduced-motion.svelte.js";
import IsoCalendarBox from "./IsoCalendar.test.svelte";

vi.mock("svelte/motion", async (importOriginal) => ({
  ...(await importOriginal<typeof import("svelte/motion")>()),
  prefersReducedMotion: (await import("#lib/test-stubs/reduced-motion.svelte.js"))
    .prefersReducedMotion,
}));

const days: WrappedDay[] = Array.from({ length: 365 }, (_, day) => ({
  day,
  date: new Date(Date.UTC(2026, 0, 1 + day)).toISOString().slice(0, 10),
  tirPercent: 50 + (day % 50),
  full: day % 40 === 0,
  coverage: 1,
}));

const failures: string[] = [];
const onError = (event: ErrorEvent) => failures.push(event.message);
const onRejection = (event: PromiseRejectionEvent) =>
  failures.push(String(event.reason?.message ?? event.reason));

afterEach(() => {
  motion.reduced = false;
  window.removeEventListener("error", onError);
  window.removeEventListener("unhandledrejection", onRejection);
  failures.length = 0;
});

const columnsHeight = (canvas: HTMLCanvasElement) => {
  const { width, height } = canvas;
  const pixels = canvas.getContext("2d")!.getImageData(0, 0, width, height).data;
  let top = height;
  let bottom = 0;
  for (let row = 0; row < height; row++) {
    for (let col = 0; col < width; col++) {
      if (pixels[(row * width + col) * 4 + 3] > 0) {
        top = Math.min(top, row);
        bottom = Math.max(bottom, row);
        break;
      }
    }
  }
  return bottom - top;
};

const STILL_FRAMES = 10;

/**
 * The columns' height on each frame from now until they stand still at `height`, or have not after
 * `limit` ms.
 */
async function heightsUntilStillAt(canvas: HTMLCanvasElement, height: number, limit = 10_000) {
  const heights: number[] = [];
  const end = performance.now() + limit;
  let still = 0;
  while (still < STILL_FRAMES && performance.now() < end) {
    await new Promise(requestAnimationFrame);
    heights.push(columnsHeight(canvas));
    still = heights.at(-1) === height ? still + 1 : 0;
  }
  return heights;
}

/**
 * The heights from where they last began to rise. The tilt raises the skyline too, then lowers it
 * again as it ends, so columns that grew before the end leave no rise after it.
 */
function lastRise(heights: number[]) {
  let start = heights.length - 1;
  while (start > 0 && heights[start - 1] <= heights[start]) start--;
  return heights.slice(start);
}

/** The first height the calendar's canvas shows. */
async function firstHeight(canvas: HTMLCanvasElement) {
  await expect.poll(() => columnsHeight(canvas)).toBeGreaterThan(0);
  return columnsHeight(canvas);
}

/** The height the columns of `days` stand at once grown, which reduced motion draws at once. */
async function grownHeight(days: WrappedDay[]) {
  motion.reduced = true;
  const { unmount } = await render(IsoCalendarBox, { days });
  const height = await firstHeight(document.querySelector("canvas")!);
  await unmount();
  motion.reduced = false;
  return height;
}

describe("the calendar skyline", () => {
  it("grows its columns as the tilt ends, without an effect loop", async () => {
    window.addEventListener("error", onError);
    window.addEventListener("unhandledrejection", onRejection);
    const full = await grownHeight(days);
    const phases: number[] = [];
    await render(IsoCalendarBox, {
      days,
      onphase: (phase: number) => phases.push(phase),
    });

    await expect.poll(() => phases, { timeout: 4000 }).toEqual([1, 2]);
    const heights = await heightsUntilStillAt(document.querySelector("canvas")!, full);

    const growth = lastRise(heights);
    expect(growth[0]).toBeGreaterThan(0);
    expect(heights.at(-1)).toBe(full);
    expect(full).toBeGreaterThan(growth[0] * 1.15);
    expect(growth.some((height) => height > growth[0] && height < full)).toBe(true);
    expect(failures).toEqual([]);
  }, 20000);

  it("stands at full height at once when motion is reduced", async () => {
    // Days with nothing in range have no height to grow to, so they stand as columns do before growth.
    const flat = await grownHeight(days.map((day) => ({ ...day, tirPercent: 0, full: false })));
    motion.reduced = true;
    const phases: number[] = [];
    await render(IsoCalendarBox, {
      days,
      onphase: (phase: number) => phases.push(phase),
    });

    await expect.poll(() => phases).toEqual([2]);
    const canvas = document.querySelector("canvas")!;
    const immediate = await firstHeight(canvas);

    expect(immediate).toBeGreaterThan(flat * 1.15);
    expect(await heightsUntilStillAt(canvas, immediate)).toEqual(
      Array(STILL_FRAMES).fill(immediate)
    );
  }, 15000);
});
