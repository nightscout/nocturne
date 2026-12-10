import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { WrappedDay } from "@nocturne/api-client";
import { motion } from "#lib/test-stubs/reduced-motion.svelte.js";
import IsoCalendarBox from "./IsoCalendar.test.svelte";

vi.mock("svelte/motion", async (importOriginal) => ({
  ...(await importOriginal<typeof import("svelte/motion")>()),
  prefersReducedMotion: (
    await import("#lib/test-stubs/reduced-motion.svelte.js")
  ).prefersReducedMotion,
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
  const pixels = canvas
    .getContext("2d")!
    .getImageData(0, 0, width, height).data;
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

const wait = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

describe("the calendar skyline", () => {
  it("grows its columns after the tilt has ended, without an effect loop", async () => {
    window.addEventListener("error", onError);
    window.addEventListener("unhandledrejection", onRejection);
    const phases: number[] = [];
    render(IsoCalendarBox, {
      days,
      onphase: (phase: number) => phases.push(phase),
    });

    await expect.poll(() => phases, { timeout: 4000 }).toEqual([1, 2]);
    const canvas = document.querySelector("canvas")!;
    await wait(1700);
    const midGrowth = columnsHeight(canvas);
    await wait(1300);
    const grown = columnsHeight(canvas);

    expect(midGrowth).toBeGreaterThan(0);
    expect(grown).toBeGreaterThan(midGrowth * 1.15);
    expect(failures).toEqual([]);
  }, 15000);

  it("stands at full height at once when motion is reduced", async () => {
    motion.reduced = true;
    const phases: number[] = [];
    render(IsoCalendarBox, {
      days,
      onphase: (phase: number) => phases.push(phase),
    });

    await expect.poll(() => phases).toEqual([2]);
    const canvas = document.querySelector("canvas")!;
    await wait(300);
    const immediate = columnsHeight(canvas);
    await wait(2500);

    expect(immediate).toBeGreaterThan(0);
    expect(columnsHeight(canvas)).toBe(immediate);
  }, 15000);
});
