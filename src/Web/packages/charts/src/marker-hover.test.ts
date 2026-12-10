import { describe, expect, it, vi } from "vitest";
import type { GlucoseChartContext } from "./context.svelte.js";
import type { GlucosePoint } from "./view/chart-data-view.svelte.js";
import { hasReading, markerHover, markerHoverPoint } from "./marker-hover.js";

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
