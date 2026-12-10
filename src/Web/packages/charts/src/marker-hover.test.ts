import { describe, expect, it, vi } from "vitest";
import { markerHover, markerHoverPoint } from "./marker-hover.js";

const time = new Date("2026-01-06T00:30:00Z");

function chart() {
  return { tooltip: { show: vi.fn() } };
}

function pointerEvent() {
  return { stopPropagation: vi.fn() } as unknown as PointerEvent;
}

describe("markerHoverPoint", () => {
  it("carries the marker's time and no reading", () => {
    expect(markerHoverPoint(time)).toMatchObject({ time, sgv: 0 });
  });
});

describe("markerHover", () => {
  it("shows the tooltip for the marker's time when the pointer enters it", () => {
    const c = chart();
    const e = pointerEvent();

    markerHover(c, time).onpointerenter(e);

    expect(c.tooltip.show).toHaveBeenCalledWith(e, markerHoverPoint(time));
  });

  it("keeps the plot's own search from replacing it while the pointer moves over the marker", () => {
    const c = chart();
    const e = pointerEvent();

    markerHover(c, time).onpointermove(e);

    expect(e.stopPropagation).toHaveBeenCalled();
    expect(c.tooltip.show).toHaveBeenCalledWith(e, markerHoverPoint(time));
  });
});
