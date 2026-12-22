import { describe, it, expect } from "vitest";
import {
  thresholdLineStops,
  continuousLineStops,
  lineStopsFor,
  fillStopsFromLineStops,
  singleColorFillStops,
  solidFillStopsFromLineStops,
  solidSingleColorFillStops,
  areaY0Accessor,
  fillStopsFor,
  drawnAreaMode,
} from "./glucose-gradient-stops";
import { glucoseRangeStops } from "../colors";
import { AreaMode, LineColorMode } from "../enums";

const thresholds = { veryLow: 55, low: 70, high: 180, veryHigh: 250 };
// axisScale: glucose value → chart pixel y. Chart top = small y, bottom = large y.
const axisScale = (mgdl: number) => 400 - (mgdl / 400) * 400;
const chartHeight = 400;

describe("thresholdLineStops", () => {
  const stops = thresholdLineStops(thresholds, axisScale, chartHeight);

  it("emits 10 stops (2 anchor + 4 transitions × 2)", () => {
    expect(stops).toHaveLength(10);
  });

  it("first stop is at offset 0 with very-high colour", () => {
    expect(stops[0][0]).toBe(0);
    expect(stops[0][1]).toContain("--glucose-very-high");
  });

  it("last stop is at offset 1 with very-low colour", () => {
    expect(stops[9][0]).toBe(1);
    expect(stops[9][1]).toContain("--glucose-very-low");
  });

  it("hard transitions: pairs share an offset", () => {
    expect(stops[1][0]).toBe(stops[2][0]); // veryHigh transition
    expect(stops[3][0]).toBe(stops[4][0]); // high transition
  });

  it("offsets increase monotonically", () => {
    for (let i = 1; i < stops.length; i++) {
      expect(stops[i][0]).toBeGreaterThanOrEqual(stops[i - 1][0]);
    }
  });

  it("computes offsets as axisScale(threshold) / chartHeight", () => {
    // axisScale(180) = 220, chartHeight = 400 → offset 0.55
    expect(stops[3][0]).toBeCloseTo(0.55);
    // axisScale(70) = 330 → offset 0.825
    expect(stops[5][0]).toBeCloseTo(0.825);
  });

  it("clamps thresholds outside the chart domain", () => {
    // axisScale(500) = -100 → clamps to offset 0
    const tightThresholds = { veryLow: 55, low: 70, high: 180, veryHigh: 500 };
    const clampedStops = thresholdLineStops(tightThresholds, axisScale, chartHeight);
    expect(clampedStops).toHaveLength(10);
    for (let i = 1; i < clampedStops.length; i++) {
      expect(clampedStops[i][0]).toBeGreaterThanOrEqual(clampedStops[i - 1][0]);
    }
  });
});

describe("continuousLineStops", () => {
  it("emits one stop per spectrum anchor", () => {
    const stops = continuousLineStops(axisScale, chartHeight);
    expect(stops.length).toBe(10);
    expect(stops[0][1]).toMatch(/^oklch\(/);
  });

  it("offsets ascend, so SVG does not clamp every stop onto the first", () => {
    const stops = continuousLineStops(axisScale, chartHeight);
    for (let i = 1; i < stops.length; i++) {
      expect(stops[i][0]).toBeGreaterThan(stops[i - 1][0]);
    }
  });

  it("puts the high end of the spectrum at the top of the chart", () => {
    const stops = continuousLineStops(axisScale, chartHeight);
    // axisScale(320) = 80 → offset 0.2; axisScale(40) = 360 → offset 0.9
    expect(stops[0][0]).toBeCloseTo(0.2);
    expect(stops[stops.length - 1][0]).toBeCloseTo(0.9);
  });
});

describe("continuousLineStops with the distinct range palette", () => {
  const stops = continuousLineStops(axisScale, chartHeight, glucoseRangeStops(thresholds));

  it("draws the range colours and no spectrum colour", () => {
    for (const [, color] of stops) expect(color).toMatch(/--glucose-/);
    expect(stops.some(([, color]) => color.startsWith("oklch("))).toBe(false);
  });

  it("puts each range colour at its threshold", () => {
    const at = (mgdl: number) =>
      stops.find(([o]) => Math.abs(o - axisScale(mgdl) / chartHeight) < 1e-9)?.[1];
    expect(at(250)).toBe("var(--glucose-very-high)");
    expect(at(180)).toBe("var(--glucose-high)");
    expect(at(125)).toBe("var(--glucose-in-range)");
    expect(at(70)).toBe("var(--glucose-low)");
    expect(at(55)).toBe("var(--glucose-very-low)");
  });

  it("ascends and ends at the very-high and very-low anchors", () => {
    for (let i = 1; i < stops.length; i++) expect(stops[i][0]).toBeGreaterThan(stops[i - 1][0]);
    expect(stops[0][1]).toBe("var(--glucose-very-high)");
    expect(stops[stops.length - 1][1]).toBe("var(--glucose-very-low)");
  });

  it("blends between anchors in oklch", () => {
    expect(stops.some(([, color]) => color.startsWith("color-mix(in oklch"))).toBe(true);
  });

  it("moves the anchors with the thresholds", () => {
    const moved = continuousLineStops(
      axisScale,
      chartHeight,
      glucoseRangeStops({ ...thresholds, high: 140 })
    );
    const high = moved.find(([, color]) => color === "var(--glucose-high)")!;
    expect(high[0]).toBeCloseTo(axisScale(140) / chartHeight);
  });

  it("is the same offsets as the stops lineStopsFor returns", () => {
    expect(
      lineStopsFor("continuous", thresholds, axisScale, chartHeight, glucoseRangeStops(thresholds))
    ).toEqual(stops);
  });

  it("keeps offsets ascending when the thresholds are out of order", () => {
    const odd = continuousLineStops(
      axisScale,
      chartHeight,
      glucoseRangeStops({ veryLow: 80, low: 70, high: 180, veryHigh: 100 })
    );
    for (let i = 1; i < odd.length; i++) expect(odd[i][0]).toBeGreaterThanOrEqual(odd[i - 1][0]);
  });

  it("leaves the default spectrum stops unchanged without a range", () => {
    const defaults = continuousLineStops(axisScale, chartHeight);
    expect(defaults).toEqual(continuousLineStops(axisScale, chartHeight, undefined));
    expect(defaults[0][1]).toBe("oklch(0.580 0.220 340.00)");
    expect(defaults[0][0]).toBeCloseTo(0.2);
  });
});

describe("fillStopsFromLineStops", () => {
  it("wraps every colour in color-mix() with offset-scaled opacity", () => {
    const lineStops: Array<[number, string]> = [
      [0, "var(--glucose-very-high)"],
      [1, "var(--glucose-very-low)"],
    ];
    const fill = fillStopsFromLineStops(lineStops, 0.5);
    expect(fill[0][1]).toBe("color-mix(in lch, var(--glucose-very-high) 50%, transparent)");
    expect(fill[1][1]).toBe("color-mix(in lch, var(--glucose-very-low) 0%, transparent)");
  });

  it("rounds opacity percentage to integer", () => {
    // offset 0.333, areaOpacity 0.6 → (1 - 0.333) * 0.6 * 100 = 40.02 → 40%
    const fill = fillStopsFromLineStops([[0.333, "var(--c)"]], 0.6);
    expect(fill[0][1]).toBe("color-mix(in lch, var(--c) 40%, transparent)");
  });
});

describe("solidFillStopsFromLineStops", () => {
  it("applies the same opacity at every offset", () => {
    const fill = solidFillStopsFromLineStops(
      [
        [0, "var(--a)"],
        [1, "var(--b)"],
      ],
      0.4
    );
    expect(fill).toEqual([
      [0, "color-mix(in lch, var(--a) 40%, transparent)"],
      [1, "color-mix(in lch, var(--b) 40%, transparent)"],
    ]);
  });
});

describe("solidSingleColorFillStops", () => {
  it("emits a flat two-stop fill", () => {
    const stops = solidSingleColorFillStops("var(--c)", 0.5);
    expect(stops[0][1]).toBe(stops[1][1]);
    expect(stops[0][1]).toBe("color-mix(in lch, var(--c) 50%, transparent)");
  });
});

describe("singleColorFillStops", () => {
  it("emits 2-stop fade", () => {
    const stops = singleColorFillStops("var(--glucose-in-range)", 0.5);
    expect(stops).toHaveLength(2);
    expect(stops[0]).toEqual([0, "color-mix(in lch, var(--glucose-in-range) 50%, transparent)"]);
    expect(stops[1]).toEqual([1, "color-mix(in lch, var(--glucose-in-range) 0%, transparent)"]);
  });
});

describe("areaY0Accessor", () => {
  it("returns undefined for baseline and full (let layerchart default to 0)", () => {
    expect(areaY0Accessor("baseline", thresholds)).toBeUndefined();
    expect(areaY0Accessor("full", thresholds)).toBeUndefined();
  });

  it("clamps to [low, high] for deviation", () => {
    const fn = areaY0Accessor("deviation", thresholds)!;
    expect(fn({ sgv: 50 })).toBe(thresholds.low);
    expect(fn({ sgv: 120 })).toBe(120);
    expect(fn({ sgv: 300 })).toBe(thresholds.high);
  });
});

describe("lineStopsFor", () => {
  it("strokes flat in single mode", () => {
    expect(lineStopsFor(LineColorMode.Single, thresholds, axisScale, chartHeight)).toBeUndefined();
  });

  it("bands the line by threshold in threshold mode", () => {
    expect(lineStopsFor(LineColorMode.Threshold, thresholds, axisScale, chartHeight)).toEqual(
      thresholdLineStops(thresholds, axisScale, chartHeight)
    );
  });

  it("runs the spectrum in continuous mode", () => {
    expect(lineStopsFor(LineColorMode.Continuous, thresholds, axisScale, chartHeight)).toEqual(
      continuousLineStops(axisScale, chartHeight)
    );
  });
});

describe("fillStopsFor", () => {
  const line = thresholdLineStops(thresholds, axisScale, chartHeight);

  it("draws no fill when the area is off", () => {
    expect(fillStopsFor(AreaMode.Off, line, "#123456", 0.5)).toBeUndefined();
  });

  it("holds the opacity flat to the bottom in full mode", () => {
    expect(fillStopsFor(AreaMode.Full, line, "#123456", 0.5)).toEqual(
      solidFillStopsFromLineStops(line, 0.5)
    );
    expect(fillStopsFor(AreaMode.Full, undefined, "#123456", 0.5)).toEqual(
      solidSingleColorFillStops("#123456", 0.5)
    );
  });

  it.each([AreaMode.Baseline, AreaMode.Deviation])("fades the opacity out in %s mode", (mode) => {
    expect(fillStopsFor(mode, line, "#123456", 0.5)).toEqual(fillStopsFromLineStops(line, 0.5));
    expect(fillStopsFor(mode, undefined, "#123456", 0.5)).toEqual(
      singleColorFillStops("#123456", 0.5)
    );
  });
});

describe("while the thresholds are not known", () => {
  it.each(Object.values(LineColorMode))("gives a %s line no stops", (mode) => {
    expect(lineStopsFor(mode, null, axisScale, chartHeight)).toBeUndefined();
  });

  it("has no deviation area, and keeps the others", () => {
    expect(areaY0Accessor(AreaMode.Deviation, null)).toBeUndefined();
    expect(drawnAreaMode(AreaMode.Deviation, null)).toBe(AreaMode.Off);
    expect(drawnAreaMode(AreaMode.Full, null)).toBe(AreaMode.Full);
    expect(drawnAreaMode(AreaMode.Deviation, thresholds)).toBe(AreaMode.Deviation);
  });
});
