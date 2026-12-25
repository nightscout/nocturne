import { describe, expect, it, vi } from "vitest";
import type { GlucoseChartContext } from "./context.svelte.js";
import { transformChartData } from "./transform.js";
import { createStaticChartView, type GlucosePoint } from "./view/chart-data-view.svelte.js";
import { TREATMENT_PROXIMITY_MS } from "./view/proximity.js";
import { hasReading, markerHover, markerHoverPoint, plotHoverTime } from "./marker-hover.js";

const time = new Date("2026-01-06T00:30:00Z");

function chart() {
  return { tooltip: { show: vi.fn() } };
}

function context(near: GlucosePoint | undefined) {
  const findNearbyGlucose = vi.fn(() => near);
  const ctx = { view: { finders: { findNearbyGlucose } } } as unknown as GlucoseChartContext;
  return { ctx, findNearbyGlucose };
}

const reading: GlucosePoint = { time, sgv: 120, color: "green" };

function pointerEvent() {
  return { stopPropagation: vi.fn() } as unknown as PointerEvent;
}

describe("markerHoverPoint", () => {
  it("carries the marker's time and no reading", () => {
    const point = markerHoverPoint(time);
    expect(point.time).toBe(time);
    expect(hasReading(point)).toBe(false);
  });
});

describe("hasReading", () => {
  it("is true for a glucose reading and false for none", () => {
    expect(hasReading(reading)).toBe(true);
    expect(hasReading(markerHoverPoint(time))).toBe(false);
    expect(hasReading(undefined)).toBe(false);
    expect(hasReading(null)).toBe(false);
  });

  it("is false for a row of another series and for a value that is no number", () => {
    const iob = { time, value: 1.2 } as unknown as GlucosePoint;

    expect(hasReading(iob)).toBe(false);
    expect(hasReading({ ...reading, sgv: Number.NaN })).toBe(false);
    expect(hasReading({ ...reading, sgv: Number.POSITIVE_INFINITY })).toBe(false);
  });
});

describe("plotHoverTime", () => {
  const after = (ms: number) => new Date(time.getTime() + ms);
  type Reading = { time: number; sgv: number; startsRun?: boolean };
  const viewWith = (glucoseData: Reading[], invalidGlucoseData: Reading[] = []) =>
    createStaticChartView({
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        glucoseData,
        invalidGlucoseData,
      }),
      range: { from: after(-3_600_000), to: after(3_600_000) },
    });
  const view = viewWith([{ time: time.getTime(), sgv: 120 }]);

  it("finds every glucose row at its own time, one with no value included", () => {
    expect(plotHoverTime(view, reading)).toBe(time);
    expect(plotHoverTime(view, { time, sgv: 0 })).toBe(time);
  });

  it("passes over a row of another series with a reading near it, before it or after it", () => {
    for (const gap of [0, TREATMENT_PROXIMITY_MS - 1, 1 - TREATMENT_PROXIMITY_MS]) {
      expect(plotHoverTime(view, { time: after(gap) })).toBeUndefined();
    }
  });

  it("finds a row of another series where no reading is near", () => {
    for (const gap of [TREATMENT_PROXIMITY_MS, -TREATMENT_PROXIMITY_MS]) {
      const row = { time: after(gap) };
      expect(plotHoverTime(view, row)).toBe(row.time);
    }
    expect(plotHoverTime(viewWith([]), { time })).toBe(time);
  });

  const at = (minutes: number) => after(minutes * 60_000);
  const readings = (...minutes: number[]) =>
    minutes.map((minute) => ({ time: at(minute).getTime(), sgv: 120 }));
  /** The minutes, of those given, at which a row of another series is found. */
  const foundAt = (view: Parameters<typeof plotHoverTime>[0], minutes: number[]) =>
    minutes.filter((minute) => plotHoverTime(view, { time: at(minute) }) !== undefined);

  it("passes over every row under the line of a sensor that reads each 15 minutes", () => {
    expect(foundAt(viewWith(readings(0, 15, 30)), [0, 5, 10, 15, 20, 25, 30])).toEqual([]);
  });

  it("passes over the row in the place of one missed reading", () => {
    expect(foundAt(viewWith(readings(0, 5, 15, 20)), [10])).toEqual([]);
  });

  it("finds the rows inside a gap in the line that are not near a reading", () => {
    const [first, second, third] = readings(0, 30, 45);
    const view = viewWith([first, { ...second, startsRun: true }, third]);

    expect(foundAt(view, [0, 4, 5, 15, 25, 26, 30, 35, 40])).toEqual([5, 15, 25]);
  });

  it("finds the rows before the first reading and after the last that are not near it", () => {
    expect(foundAt(viewWith(readings(0, 15)), [-10, -5, -4, 19, 20, 25])).toEqual([
      -10, -5, 20, 25,
    ]);
  });

  it("takes the line from the drawn readings, not from an invalid one between them", () => {
    const invalid = readings(15);
    const [first, second] = readings(0, 30);

    expect(foundAt(viewWith([first, second], invalid), [5, 10, 20, 25])).toEqual([]);
    expect(
      foundAt(viewWith([first, { ...second, startsRun: true }], invalid), [5, 10, 15, 20, 25])
    ).toEqual([5, 10, 20, 25]);
  });

  it("has no time for a row that carries none", () => {
    expect(plotHoverTime(view, { rate: 0.8 } as unknown as { time: Date })).toBeUndefined();
  });
});

describe("markerHover with no reading near the marker", () => {
  it("shows the tooltip for the marker's time when the pointer enters it", () => {
    const c = chart();
    const e = pointerEvent();
    const { ctx, findNearbyGlucose } = context(undefined);

    markerHover(c, ctx, time).onpointerenter(e);

    expect(findNearbyGlucose).toHaveBeenCalledWith(time);
    expect(c.tooltip.show).toHaveBeenCalledWith(e, markerHoverPoint(time));
  });

  it("keeps the plot's own search from replacing it while the pointer moves over the marker", () => {
    const c = chart();
    const e = pointerEvent();

    markerHover(c, context(undefined).ctx, time).onpointermove(e);

    expect(e.stopPropagation).toHaveBeenCalled();
    expect(c.tooltip.show).toHaveBeenCalledWith(e, markerHoverPoint(time));
  });

  it("leaves the host's tooltip alone where the host has no view of readings", () => {
    const c = chart();
    const enter = pointerEvent();
    const move = pointerEvent();
    const hover = markerHover(c, {} as Pick<GlucoseChartContext, "view">, time);

    hover.onpointerenter(enter);
    hover.onpointermove(move);

    expect(c.tooltip.show).not.toHaveBeenCalled();
    expect(move.stopPropagation).not.toHaveBeenCalled();
  });
});

describe("markerHover with a reading near the marker", () => {
  it("leaves the plot's own tooltip alone on enter and move", () => {
    const c = chart();
    const enter = pointerEvent();
    const move = pointerEvent();
    const hover = markerHover(c, context(reading).ctx, time);

    hover.onpointerenter(enter);
    hover.onpointermove(move);

    expect(c.tooltip.show).not.toHaveBeenCalled();
    expect(move.stopPropagation).not.toHaveBeenCalled();
  });
});
