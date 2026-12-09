import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it } from "vitest";
import type { WrappedDay } from "@nocturne/api-client";
import IsoCalendarBox from "./IsoCalendar.test.svelte";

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

describe("the calendar skyline", () => {
  it("grows its columns without an effect loop", async () => {
    window.addEventListener("error", onError);
    window.addEventListener("unhandledrejection", onRejection);
    const phases: number[] = [];
    render(IsoCalendarBox, {
      days,
      onphase: (phase: number) => phases.push(phase),
    });

    await expect.poll(() => phases, { timeout: 4000 }).toEqual([1, 2]);
    const canvas = document.querySelector("canvas")!;
    await new Promise((resolve) => setTimeout(resolve, 500));
    const flat = columnsHeight(canvas);
    await new Promise((resolve) => setTimeout(resolve, 4000));

    expect(columnsHeight(canvas)).toBeGreaterThan(flat * 1.2);

    expect(
      failures.filter((message) =>
        message.includes("effect_update_depth_exceeded")
      )
    ).toEqual([]);
    expect(failures).toEqual([]);
  }, 15000);
});
