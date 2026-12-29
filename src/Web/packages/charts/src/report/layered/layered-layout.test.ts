import { describe, expect, it } from "vitest";
import type { ReportField, ReportLayer, ReportPanel, ReportRow, ReportTrack } from "../types.js";
import {
  AXIS_CLEARANCE,
  AXIS_ROOM,
  areaPath,
  axisGroups,
  closedDay,
  bandParts,
  bandSets,
  barRects,
  groupAt,
  groupSpan,
  hasValues,
  labelledGlyphs,
  laneNames,
  lineEnds,
  legend,
  legendDescription,
  linePath,
  loneRunMarks,
  nearestSlot,
  MINUTE_ORIGIN,
  paintOrder,
  placeGlyphs,
  rawAcross,
  reachedWords,
  type ReachedMark,
  rowMatch,
  rowsAt,
  sharedValueExtents,
  sideScales,
  slots,
  spanRects,
  STEP_ROOM,
  stepMarks,
  stepValueAt,
  spanLabel,
  tipEntries,
  toDomain,
  trackBands,
  withHorizon,
  withLayerColors,
  wordsWithin,
  xExtent,
} from "./layered-layout.js";
import { COHORT_HUES, cohortBands } from "../percentile-bands.js";

const glucose = {
  name: "glucose",
  label: "Glucose",
  kind: "number" as const,
  unit: "mg/dL",
  color: "glucose-in-range" as const,
  glucoseScale: true,
};
const iob = {
  name: "iob",
  label: "IOB",
  kind: "number" as const,
  unit: "U",
  color: "insulin-bolus" as const,
};
const time = { name: "time", label: "Time", kind: "time" as const };

function layer(over: Partial<ReportLayer>): ReportLayer {
  return {
    id: "l",
    title: "Layer",
    mark: "line",
    bindings: { x: "time", y: ["glucose"] },
    xKind: "time",
    unit: "mg/dL",
    side: "left",
    status: "ok",
    window: { from: 0, to: 1 },
    fields: [time, glucose],
    rows: [],
    ...over,
  };
}

const track = (layers: ReportLayer[], height = 1): ReportTrack => ({ id: "t", height, layers });

describe("a layered chart's layout", () => {
  it("includes a local-day point before a mixed timeline's partial-day window", () => {
    const daily = layer({
      xKind: "day",
      bindings: { x: "day", y: ["glucose"] },
      rows: [{ day: 0, glucose: 7 }],
    });
    const hourly = layer({ rows: [{ time: 12 * 3600000, glucose: 140 }] });
    expect(
      xExtent({
        tracks: [track([daily, hourly])],
        xKind: "time",
        window: { from: 12 * 3600000, to: 18 * 3600000 },
      })
    ).toEqual([0, 18 * 3600000]);
  });
  it("shares the plot's height among tracks by their weights, with a gap between them", () => {
    const bands = trackBands([{ height: 2 }, { height: 1 }, { height: 0.5 }], 378, 10);

    expect(bands.map((b) => Math.round(b.height))).toEqual([200, 100, 50]);
    expect(bands[1].top).toBeCloseTo(210);
    expect(bands[2].bottom).toBeCloseTo(370);
  });

  it("keeps the lowest track clear of the time axis, so its zero does not sit on the axis labels", () => {
    const [only] = trackBands([{ height: 1 }], 120);

    expect(only.bottom).toBe(120 - AXIS_CLEARANCE);
    expect(AXIS_CLEARANCE).toBeGreaterThanOrEqual(6);
  });

  it("gives a track a left and a right scale, each over its own layers, the glucose side reaching the high limit", () => {
    const band = { top: 0, bottom: 100, height: 100 };
    const t = track([
      layer({ id: "g", rows: [{ time: 0, glucose: 120 }] }),
      layer({
        id: "i",
        side: "right",
        unit: "U",
        bindings: { x: "time", y: ["iob"] },
        fields: [time, iob],
        rows: [{ time: 0, iob: 2 }],
      }),
    ]);

    const { left, right } = sideScales(t, band, 180);

    expect(left?.unit).toBe("mg/dL");
    expect(left?.domain[1]).toBeGreaterThanOrEqual(180);
    expect(right?.unit).toBe("U");
    expect(right?.domain[1]).toBeLessThan(3);
    expect(left?.toPixel(0)).toBe(100);
    expect(right?.toPixel(0)).toBe(100);
  });

  it("keeps a side for a layer that was not read, with no values on it", () => {
    const t = track([layer({ id: "g", status: "not_permitted", rows: [] })]);

    expect(sideScales(t, { top: 0, bottom: 50, height: 50 }, null).left?.domain[0]).toBe(0);
  });

  it("lays minutes of the day and from an event on a time axis from one origin", () => {
    expect(toDomain("time_of_day", 90)).toEqual(new Date(MINUTE_ORIGIN + 90 * 60_000));
    expect(toDomain("offset", -30)).toEqual(new Date(MINUTE_ORIGIN - 30 * 60_000));
    expect(toDomain("value", 4.2)).toBe(4.2);
    expect(toDomain("time", 1000)).toEqual(new Date(1000));
  });

  it("spans the window over time, the whole day over a time of day, and the rows elsewhere", () => {
    const rows = (xs: number[]) => xs.map((x) => ({ x, value: 1 }));
    const panel = (
      xKind: ReportPanel["xKind"],
      xs: number[]
    ): Pick<ReportPanel, "tracks" | "window" | "xKind"> => ({
      xKind,
      window: { from: 10, to: 20 },
      tracks: [track([layer({ bindings: { x: "x", y: ["value"] }, rows: rows(xs) })])],
    });

    expect(xExtent(panel("time", [1, 2]))).toEqual([10, 20]);
    expect(xExtent(panel("time_of_day", [1, 2]))).toEqual([0, 1440]);
    expect(xExtent(panel("lag", [-180, 0, 180]))).toEqual([-180, 180]);
    expect(xExtent(panel("day", [0, 86_400_000]))).toEqual([0, 2 * 86_400_000]);
  });

  it("finds every series' row at the slot nearest the pointer, and none past the tolerance", () => {
    const bands = layer({
      mark: "band",
      bindings: { x: "minute", y: ["p50"], edges: ["p25", "p75"], series: "series" },
      rows: [
        { minute: 0, series: "A", p50: 1 },
        { minute: 0, series: "B", p50: 2 },
        { minute: 5, series: "A", p50: 3 },
      ],
    });

    const match = { tolerance: 5, markerTolerance: 1, gridded: false };
    expect(rowsAt(bands, 1, match).map((r) => r.series)).toEqual(["A", "B"]);
    expect(rowsAt(bands, 4, match).map((r) => r.p50)).toEqual([3]);
    expect(rowsAt(bands, 40, match)).toEqual([]);
  });

  it("draws a span of one instant as a tick, and finds it within a marker's tolerance", () => {
    const events = layer({
      mark: "spans",
      bindings: { start: "start", end: "end", category: "kind" },
      rows: [
        { kind: "Site", start: 100, end: 100 },
        { kind: "Mode", start: 0, end: 400 },
      ],
    });
    const match = { tolerance: 5, markerTolerance: 10, gridded: false };

    expect(spanRects(events, { top: 0, bottom: 20, height: 20 }, (x) => x).spans[0].width).toBe(2);
    expect(rowsAt(events, 104, match).map((r) => r.kind)).toEqual(["Site", "Mode"]);
    expect(rowsAt(events, 106, match).map((r) => r.kind)).toEqual(["Mode"]);
    expect(rowsAt(events, 401, match)).toEqual([]);
  });

  it("gives a step line's tooltip the last row at or before the pointer, the value the step draws there", () => {
    const rate = {
      name: "rate",
      label: "Basal rate",
      kind: "number" as const,
      unit: "U/h",
      step: true,
    };
    const basal = layer({
      bindings: { x: "time", y: ["rate"] },
      fields: [time, rate],
      rows: [
        { time: 0, rate: 0.8 },
        { time: 100, rate: 1.2 },
      ],
    });
    const match = { tolerance: 10, markerTolerance: 1, gridded: false };

    expect(rowsAt(basal, 90, match).map((r) => r.rate)).toEqual([0.8]);
    expect(rowsAt(basal, 400, match).map((r) => r.rate)).toEqual([1.2]);
    expect(rowsAt(basal, -1, match)).toEqual([]);
  });

  it("matches a gridded panel's slot exactly, never a neighbouring slot", () => {
    const folded = layer({
      rows: [
        { time: 0, glucose: 100 },
        { time: 900_000, glucose: 120 },
      ],
    });
    const match = { tolerance: 1_800_000, markerTolerance: 1, gridded: true };

    expect(rowsAt(folded, 900_000, match).map((r) => r.glucose)).toEqual([120]);
    expect(rowsAt(folded, 1_800_000, match)).toEqual([]);
  });

  it("gives a treatment marker its own narrow tolerance, so a marker far from the pointer is not listed", () => {
    const markers = layer({
      mark: "markers",
      bindings: { x: "time", y: ["iob"] },
      fields: [time, iob],
      rows: [{ time: 3_600_000, iob: 2 }],
    });
    const panel = {
      tracks: [track([markers])],
      window: { from: 0, to: 86_400_000 },
      xKind: "time" as const,
      grid: null,
    };
    const match = rowMatch(panel, 7_200_000);

    expect(match.markerTolerance).toBe(864_000);
    expect(rowsAt(markers, 3_600_000 + 600_000, match)).toHaveLength(1);
    expect(rowsAt(markers, 3_600_000 + 3_000_000, match)).toEqual([]);
    expect(rowMatch({ ...panel, grid: 15 }, 1).gridded).toBe(true);
    expect(rowMatch({ ...panel, xKind: "day", grid: 15 }, 1).gridded).toBe(false);
  });

  it("lists the slots every drawn layer has a row at, once each, in order", () => {
    const panel = {
      tracks: [
        track([
          layer({ rows: [{ time: 5 }, { time: 1 }] }),
          layer({ id: "x", status: "failed", rows: [{ time: 99 }] }),
        ]),
        track([layer({ id: "b", rows: [{ time: 1 }, { time: 3 }] })]),
      ],
    };

    expect(slots(panel)).toEqual([1, 3, 5]);
  });

  it("colours each cohort of a band in its cohort's hue and draws a comparison range apart", () => {
    const sets = bandSets(
      layer({
        mark: "band",
        bindings: { x: "minute", y: ["p50"], edges: ["p25", "p75"], series: "series" },
        rows: [
          { minute: 0, series: "Lunch", cohort: 2, p50: 1 },
          { minute: 0, series: "Lunch", cohort: 2, range: "comparison", p50: 1 },
          { minute: 0, series: "Dinner", cohort: 1, p50: 1 },
        ],
      })
    );

    expect(sets.map((s) => [s.label, s.comparison, s.line])).toEqual([
      ["Lunch", false, "var(--chart-3)"],
      ["Lunch", true, "var(--chart-3)"],
      ["Dinner", false, "var(--chart-1)"],
    ]);
  });

  it("keeps the field's colour for a band of one group and no comparison range", () => {
    const one = bandSets(
      layer({
        mark: "band",
        bindings: { x: "minute", y: ["glucose"], edges: ["glucose", "glucose"], series: "series" },
        rows: [
          { minute: 0, series: "Lows", cohort: 1, glucose: 1 },
          { minute: 5, series: "Lows", cohort: 1, glucose: 2 },
        ],
      })
    );
    expect(one.map((s) => [s.label, s.line])).toEqual([["Lows", "var(--glucose-in-range)"]]);

    const withRange = bandSets(
      layer({
        mark: "band",
        bindings: { x: "minute", y: ["p50"], edges: ["p25", "p75"], series: "series" },
        rows: [
          { minute: 0, series: "Lows", cohort: 1, p50: 1 },
          { minute: 0, series: "Lows", cohort: 1, range: "comparison", p50: 1 },
        ],
      })
    );
    expect(withRange.map((s) => s.line)).toEqual(["var(--chart-1)", "var(--chart-1)"]);
  });

  it("gives a band with no series the layer's colour, or the hue the API gave it", () => {
    expect(bandSets(layer({ mark: "band" }))[0].line).toBe("var(--glucose-in-range)");
    expect(bandSets(layer({ mark: "band", color: "chart-4" }))[0].line).toBe("var(--chart-4)");
  });

  it("stacks bars on a continuous axis from the last part's top, each in its field's colour", () => {
    const bars = layer({
      mark: "bars",
      bindings: { x: "time", y: ["glucose", "iob"], stacked: true },
      fields: [time, glucose, iob],
      rows: [
        { time: 0, glucose: 2, iob: 3 },
        { time: 10, glucose: 1, iob: 1 },
      ],
    });
    const rects = barRects(
      bars,
      (x) => x * 10,
      (v) => 100 - v * 10,
      200
    );

    expect(rects.map((r) => [r.y, r.height, r.color])).toEqual([
      [80, 20, "var(--glucose-in-range)"],
      [50, 30, "var(--insulin-bolus)"],
      [90, 10, "var(--glucose-in-range)"],
      [80, 10, "var(--insulin-bolus)"],
    ]);
  });

  it("centres a day's bar on the middle of the day, inside the axis that runs to the end of the last day", () => {
    const day = { name: "day", label: "Day", kind: "day" as const };
    const bars = layer({
      mark: "bars",
      xKind: "day",
      bindings: { x: "day", y: ["iob"] },
      fields: [day, iob],
      rows: [
        { day: 0, iob: 1 },
        { day: 86_400_000, iob: 2 },
      ],
    });
    const rects = barRects(
      bars,
      (x) => x / 864_000,
      (v) => 100 - v,
      200
    );

    expect(rects.map((r) => r.x + r.width / 2)).toEqual([50, 150]);
  });

  it("puts each span in its category's lane, in the row's own colour", () => {
    const spans = layer({
      mark: "spans",
      bindings: { start: "start", end: "end", category: "kind" },
      fields: [
        { name: "kind", label: "Kind", kind: "category" },
        { name: "label", label: "Name", kind: "category", colorField: "color" },
        { name: "start", label: "Start", kind: "time" },
        { name: "end", label: "End", kind: "time" },
      ],
      rows: [
        { kind: "Pump mode", label: "Automatic", start: 0, end: 10, color: "pump-mode-automatic" },
        { kind: "Override", label: "Exercise", start: 2, end: 4, color: "not-a-colour" },
      ],
    });

    const { lanes, spans: rects } = spanRects(
      spans,
      { top: 0, bottom: 40, height: 40 },
      (x) => x * 10
    );

    expect(lanes.map((l) => [l.name, l.y])).toEqual([
      ["Pump mode", 0],
      ["Override", 20],
    ]);
    expect(rects.map((r) => [r.x, r.width, r.label, r.color])).toEqual([
      [0, 100, "Automatic", "var(--pump-mode-automatic)"],
      [20, 20, "Exercise", "var(--muted-foreground)"],
    ]);
  });

  it("sets a marker on the track's line at the nearest reading, a carb above a bolus", () => {
    const line = layer({
      rows: [
        { time: 0, glucose: 100 },
        { time: 10, glucose: 200 },
      ],
    });
    const markers = layer({
      id: "m",
      mark: "markers",
      side: "none",
      markers: [
        { time: 9, kind: "bolus", amount: 2 },
        { time: 9, kind: "carbs", amount: 30 },
      ],
    });
    const t = track([line, markers]);

    const glyphs = placeGlyphs(
      markers,
      t,
      { top: 0, bottom: 300, height: 300 },
      (x) => x,
      () => (v) => 300 - v
    );

    expect(glyphs.map((g) => [g.kind, g.y])).toEqual([
      ["bolus", 100],
      ["carbs", 66],
    ]);
  });

  it("names each drawn layer in the legend, with no swatch for a glucose line or a lane", () => {
    const entries = legend({
      tracks: [
        track([
          layer({ id: "g", title: "Glucose" }),
          layer({
            id: "h",
            title: "Glucose again",
            color: "chart-1",
            context: "Glucose, mean per 15 minutes",
          }),
          layer({ id: "s", title: "Modes", mark: "spans", side: "none" }),
          layer({ id: "x", title: "Hidden", status: "not_permitted" }),
        ]),
      ],
    });

    expect(entries.map((e) => [e.title, e.color])).toEqual([
      ["Glucose", null],
      ["Glucose again", "var(--chart-1)"],
      ["Modes", null],
    ]);
    expect(entries.map((e) => e.context)).toEqual([null, "Glucose, mean per 15 minutes", null]);
  });
});

describe("tracks along different axes", () => {
  const DAY = 86_400_000;
  const dayLayer = (rows: { day: number; hours: number }[]) =>
    layer({
      id: "sleep",
      mark: "bars",
      xKind: "day",
      bindings: { x: "day", y: ["hours"] },
      fields: [
        { name: "day", label: "Night", kind: "day" },
        { name: "hours", label: "Sleep", kind: "number", unit: "h" },
      ],
      rows,
    });
  const panelOf = (tracks: ReportTrack[], xKind: ReportPanel["xKind"] = "time"): ReportPanel => ({
    id: "p",
    kind: "chart",
    status: "ok",
    window: { from: 0, to: 2 * DAY },
    fields: [],
    rows: [],
    summary: "",
    xKind,
    tracks,
  });

  it("puts consecutive tracks along one axis in one group, and starts a group where the axis changes", () => {
    const panel = panelOf([
      { ...track([layer({})]), id: "a", xKind: "time" },
      { ...track([dayLayer([])]), id: "b", xKind: "time" },
      { ...track([layer({ xKind: "time_of_day" })]), id: "c", xKind: "time_of_day" },
    ]);

    const groups = axisGroups(panel);

    expect(groups.map((g) => [g.kind, g.first, g.panel.tracks.map((t) => t.id)])).toEqual([
      ["time", 0, ["a", "b"]],
      ["time_of_day", 2, ["c"]],
    ]);
    expect(groups[1].panel.xKind).toBe("time_of_day");
  });

  it("draws a track along days beside tracks along time on their time axis, as one group", () => {
    const panel = panelOf([
      { ...track([layer({})]), id: "a", xKind: "time" },
      { ...track([dayLayer([])]), id: "b", xKind: "day" },
    ]);

    expect(axisGroups(panel).map((g) => [g.kind, g.panel.xKind, g.panel.tracks.length])).toEqual([
      ["time", "time", 2],
    ]);
  });

  it("takes the panel's axis for a track that carries none, so an older result is one group", () => {
    expect(axisGroups(panelOf([track([layer({})]), track([layer({})])])).length).toBe(1);
  });

  it("reads each group at the same horizontal position: the same fraction of its own extent", () => {
    const panel = panelOf([
      { ...track([layer({})]), id: "a", xKind: "time" },
      { ...track([layer({ xKind: "time_of_day" })]), id: "b", xKind: "time_of_day" },
    ]);

    expect(rawAcross(axisGroups(panel), DAY)).toEqual([DAY, 720]);
  });

  it("finds a day's row anywhere in the day on a time track, and not past its end", () => {
    const sleep = dayLayer([
      { day: 0, hours: 7 },
      { day: DAY, hours: 6 },
    ]);
    const match = rowMatch(panelOf([track([sleep])]), 5 * 60_000);

    expect(rowsAt(sleep, 15 * 3_600_000, match)).toEqual([{ day: 0, hours: 7 }]);
    expect(rowsAt(sleep, DAY + 1, match)).toEqual([{ day: DAY, hours: 6 }]);
    expect(rowsAt(sleep, 3 * DAY, match)).toEqual([]);
  });

  it("cuts a day's bar to the plot where the window starts or ends inside the day", () => {
    const sleep = dayLayer([{ day: 0, hours: 7 }]);
    const x = (raw: number) => ((raw - DAY / 2) / DAY) * 100;

    const [bar] = barRects(sleep, x, (v) => 100 - v, 100);

    expect(bar.x).toBe(0);
    expect(bar.width).toBeCloseTo(40);
  });

  it("leaves room for a bottom axis above each track that starts a new axis group", () => {
    const plain = trackBands([{ height: 1 }, { height: 1 }], 300, 10);
    const split = trackBands([{ height: 1 }, { height: 1 }], 300, 10, [true, true]);

    expect(split[1].top - split[0].bottom).toBe(10 + AXIS_ROOM);
    expect(split[1].bottom).toBeCloseTo(plain[1].bottom);
  });
});

describe("a chart's description", () => {
  const entries = [
    { title: "Low", unit: "mg/dL", group: null },
    { title: "High", unit: "mg/dL", group: "Breakfast" },
    { title: "Mean", unit: null, group: null },
  ];

  it("lists the layers as one image, in the interface language", () => {
    expect(legendDescription(entries, { locale: "en", language: "en", hour12: false })).toBe(
      "Low (mg/dL), High (mg/dL, Breakfast), and Mean"
    );
    expect(legendDescription(entries, { locale: "en", language: "de", hour12: false })).toBe(
      "Low (mg/dL), High (mg/dL, Breakfast) und Mean"
    );
  });

  it("uses the regional format's words when no language is given", () => {
    expect(legendDescription(entries, { locale: "de-DE", hour12: false })).toBe(
      "Low (mg/dL), High (mg/dL, Breakfast) und Mean"
    );
  });

  it("is empty for a chart with no layers", () => {
    expect(legendDescription([], { locale: "en", hour12: false })).toBe("");
  });
});

describe("a band's legend", () => {
  const p25 = { name: "p25", label: "Glucose P25", kind: "number" as const, unit: "mg/dL" };
  const p75 = { name: "p75", label: "Glucose P75", kind: "number" as const, unit: "mg/dL" };
  const median = { name: "p50", label: "Glucose median", kind: "number" as const, unit: "mg/dL" };
  const band = (over: Partial<ReportLayer>) =>
    layer({
      mark: "band",
      color: "cat-1" as ReportLayer["color"],
      bindings: { x: "time", y: ["p50"], edges: ["p25", "p75"] },
      fields: [time, median, p25, p75],
      spans: [{ label: "Glucose P25–P75", low: "p25", high: "p75" }],
      ...over,
    });

  it("names the middle line and the shaded span, each in the colour it is drawn in", () => {
    const [set] = bandSets(band({}));
    const parts = bandParts(band({}));

    expect(parts.map((p) => [p.label, p.shape, p.color])).toEqual([
      ["Glucose median", "line", set.line],
      ["Glucose P25–P75", "fill", set.inner],
    ]);
    expect(legend({ tracks: [track([band({})])] })[0].parts).toEqual(parts);
  });

  it("gives a middle line coloured by glucose no one colour, so its swatch shows the glucose colours", () => {
    const coloured = band({
      color: null,
      fields: [time, { ...median, glucoseScale: true }, p25, p75],
    });

    expect(bandParts(coloured)[0]).toMatchObject({ shape: "line", color: null });
  });

  it("names nothing more for a mark that is not a band", () => {
    expect(bandParts(layer({}))).toEqual([]);
  });
});

describe("the tooltip's entries", () => {
  const p25 = {
    name: "p25",
    label: "Glucose P25, days with exercise",
    kind: "number" as const,
    unit: "mg/dL",
  };
  const p75 = {
    name: "p75",
    label: "Glucose P75, days with exercise",
    kind: "number" as const,
    unit: "mg/dL",
  };
  const median = {
    name: "p50",
    label: "Glucose median, days with exercise",
    kind: "number" as const,
    unit: "mg/dL",
  };
  const text = (value: unknown, field: { unit?: string | null }, unit: boolean) =>
    `${value}${unit && field.unit ? ` ${field.unit}` : ""}`;
  const band = layer({
    id: "exercise",
    title: "Days with exercise",
    mark: "band",
    color: "cat-1" as ReportLayer["color"],
    bindings: { x: "time", y: ["p50"], edges: ["p25", "p75"] },
    fields: [time, median, p25, p75],
  });

  it("gives a band one entry: its name, its middle value and its shaded span's ends, with its sentence under it", () => {
    const entries = tipEntries(
      band,
      [{ time: 0, p50: 152, p25: 118, p75: 185, sentence: "At 07:05: 4 readings." }],
      text
    );

    expect(entries).toEqual([
      expect.objectContaining({
        label: "Days with exercise",
        value: "152 mg/dL",
        range: "118–185",
        notes: ["At 07:05: 4 readings."],
      }),
    ]);
  });

  it("lists a four-edge band's middle under the middle's name, then its inner and outer spans as one entry each", () => {
    const edge = (name: string, label: string) => ({
      name,
      label,
      kind: "number" as const,
      unit: "mg/dL",
    });
    const profile = layer({
      id: "profile",
      title: "Glucose by hour",
      mark: "band",
      color: "cat-1" as ReportLayer["color"],
      bindings: { x: "time", y: ["p50"], edges: ["p10", "p25", "p75", "p90"] },
      fields: [
        time,
        edge("p50", "Glucose median"),
        edge("p10", "Glucose P10"),
        edge("p25", "Glucose P25"),
        edge("p75", "Glucose P75"),
        edge("p90", "Glucose P90"),
      ],
    });

    const entries = tipEntries(
      profile,
      [{ time: 0, p10: 80, p25: 100, p50: 130, p75: 170, p90: 220, sentence: "At 00:00." }],
      text
    );

    expect(entries.map((e) => [e.label, e.value, e.range])).toEqual([
      ["Glucose median", "130 mg/dL", null],
      ["Glucose P25–P75", "100–170 mg/dL", null],
      ["Glucose P10–P90", "80–220 mg/dL", null],
    ]);
    expect(entries.at(-1)?.notes).toEqual(["At 00:00."]);
  });

  it("says a row's word in place of the number of the field that names it", () => {
    const worded = { ...glucose, wordField: "sensorRange" };
    const line = layer({
      mark: "line",
      fields: [time, worded, iob],
      bindings: { x: "time", y: ["glucose", "iob"] },
    });
    const at = (row: ReportRow) => tipEntries(line, [row], text).map((e) => e.value);

    expect(at({ time: 0, glucose: 401, iob: 1, sensorRange: "HIGH" })).toEqual(["HIGH", "1 U"]);
    expect(at({ time: 0, glucose: 300, iob: 1 })).toEqual(["300 mg/dL", "1 U"]);
  });

  it("leaves out a four-edge band's span where one of its ends is missing", () => {
    const edge = (name: string, label: string) => ({
      name,
      label,
      kind: "number" as const,
      unit: "mg/dL",
    });
    const profile = layer({
      id: "profile",
      title: "Glucose by hour",
      mark: "band",
      bindings: { x: "time", y: ["p50"], edges: ["p10", "p25", "p75", "p90"] },
      fields: [
        time,
        edge("p50", "Glucose median"),
        edge("p10", "Glucose P10"),
        edge("p25", "Glucose P25"),
        edge("p75", "Glucose P75"),
        edge("p90", "Glucose P90"),
      ],
    });

    const entries = tipEntries(
      profile,
      [{ time: 0, p10: null, p25: 100, p50: 130, p75: 170, p90: 220 }],
      text
    );

    expect(entries.map((e) => e.label)).toEqual(["Glucose median", "Glucose P25–P75"]);
  });

  it("names a span by its low edge and the words of its high edge that differ", () => {
    expect(spanLabel("Glucose P25", "Glucose P75")).toBe("Glucose P25–P75");
    expect(spanLabel("Low", "High")).toBe("Low–High");
    expect(spanLabel("Same", "Same")).toBe("Same–Same");
  });

  it("gives a band of edges only one entry: its name and its two values, not each edge's field name", () => {
    const low = {
      name: "targetLow",
      label: "Target range low",
      kind: "number" as const,
      unit: "mg/dL",
    };
    const high = {
      name: "targetHigh",
      label: "Target range high",
      kind: "number" as const,
      unit: "mg/dL",
    };
    const target = layer({
      id: "target",
      title: "Target range",
      mark: "band",
      bindings: { x: "time", edges: ["targetLow", "targetHigh"] },
      fields: [time, low, high],
    });

    const entries = tipEntries(target, [{ time: 0, targetLow: 70, targetHigh: 180 }], text);

    expect(entries.map((e) => [e.label, e.value, e.range])).toEqual([
      ["Target range", "70–180 mg/dL", null],
    ]);
  });

  it("lists each field of a line, and puts the sentences under the layer's last entry only", () => {
    const line = layer({
      bindings: { x: "time", y: ["glucose", "iob"] },
      fields: [time, glucose, iob],
      title: "Glucose",
    });

    const entries = tipEntries(line, [{ time: 0, glucose: 120, iob: 1.5, sentence: "One." }], text);

    expect(entries.map((e) => [e.label, e.value, e.range, e.notes])).toEqual([
      ["Glucose · Glucose", "120 mg/dL", null, []],
      ["Glucose · IOB", "1.5 U", null, ["One."]],
    ]);
  });
});

describe("what the chart names", () => {
  const text = (value: unknown, field: { unit?: string | null }, unit: boolean) =>
    `${value}${unit && field.unit ? ` ${field.unit}` : ""}`;

  it("names each span in the tooltip by its lane, not by the layer", () => {
    const spans = layer({
      id: "modes",
      title: "Modes and overrides",
      mark: "spans",
      bindings: { start: "start", end: "end", category: "kind" },
      fields: [
        { name: "kind", label: "Kind", kind: "category" },
        { name: "label", label: "Name", kind: "category", colorField: "color" },
      ],
    });

    const entries = tipEntries(
      spans,
      [
        { kind: "Pump mode", label: "Automatic" },
        { kind: "Profile", label: "Default" },
      ],
      text
    );

    expect(entries.map((e) => [e.label, e.value])).toEqual([
      ["Pump mode", "Automatic"],
      ["Profile", "Default"],
    ]);
  });

  it("adds a series' name to a tooltip entry only where the layer draws more than one", () => {
    const one = layer({
      title: "Insulin on board",
      bindings: { x: "time", y: ["iob"], series: "series" },
      fields: [time, iob],
      rows: [{ time: 0, iob: 1, series: "Lows" }],
    });
    const two = { ...one, rows: [...one.rows, { time: 0, iob: 2, series: "Highs" }] };

    expect(tipEntries(one, one.rows, text).map((e) => e.label)).toEqual(["Insulin on board"]);
    expect(tipEntries(two, two.rows, text).map((e) => e.label)).toEqual([
      "Insulin on board · Lows",
      "Insulin on board · Highs",
    ]);
  });

  it("gives a layer's group in the legend and the tooltip where the API names one", () => {
    const grouped = layer({
      title: "Glucose",
      group: "Days with a low",
      rows: [{ time: 0, glucose: 100 }],
    });
    const panel = { tracks: [track([grouped])] };

    expect(legend(panel)[0]).toEqual(
      expect.objectContaining({ title: "Glucose", unit: "mg/dL", group: "Days with a low" })
    );
    expect(tipEntries(grouped, grouped.rows, text)[0].label).toBe("Glucose · Days with a low");
  });

  it("runs minutes from an event to the end of the last slot, so the window's last tick is drawn", () => {
    const offset = layer({
      xKind: "offset",
      bindings: { x: "minute", y: ["glucose"] },
      rows: [-240, -235, 110, 115].map((minute) => ({ minute, glucose: 100 })),
    });

    expect(
      xExtent({ tracks: [track([offset])], window: { from: 0, to: 1 }, xKind: "offset" })
    ).toEqual([-240, 120]);
  });

  it("knows a chart whose rows hold no values, so it draws no empty axes", () => {
    expect(hasValues({ tracks: [track([layer({ rows: [{ time: 0, glucose: null }] })])] })).toBe(
      false
    );
    expect(hasValues({ tracks: [track([layer({ rows: [{ time: 0, glucose: 90 }] })])] })).toBe(
      true
    );
  });

  it("lists every spans lane's name, so the plot leaves room for the longest", () => {
    const spans = layer({
      mark: "spans",
      bindings: { start: "s", end: "e", category: "kind" },
      rows: [{ kind: "Pump mode" }, { kind: "Override" }, { kind: "Pump mode" }],
    });

    expect(laneNames({ tracks: [track([spans])] })).toEqual(["Pump mode", "Override"]);
  });
});

describe("the pointer over tracks along different axes", () => {
  const groups = [
    { kind: "time" as const, first: 0, panel: {} as ReportPanel },
    { kind: "value" as const, first: 2, panel: {} as ReportPanel },
  ];
  const bands = [
    { top: 0, bottom: 100, height: 100 },
    { top: 118, bottom: 150, height: 32 },
    { top: 192, bottom: 300, height: 108 },
  ];

  it("spans a group's tracks and no other's", () => {
    expect(groupSpan(groups, bands, 0)).toEqual({ top: 0, bottom: 150 });
    expect(groupSpan(groups, bands, 1)).toEqual({ top: 192, bottom: 300 });
  });

  it("is over the group whose tracks or bottom axis it reaches", () => {
    expect(groupAt(groups, bands, 60)).toBe(0);
    expect(groupAt(groups, bands, 150 + AXIS_ROOM)).toBe(0);
    expect(groupAt(groups, bands, 200)).toBe(1);
  });

  it("snaps to the nearest slot of a group", () => {
    expect(nearestSlot([0, 60, 120], 70)).toBe(60);
    expect(nearestSlot([], 70)).toBeNull();
  });
});

describe("treatment amounts", () => {
  it("writes an amount only where it is clear of the last one written of its kind", () => {
    const glyph = (key: string, x: number, kind: "bolus" | "carbs" = "bolus") => ({
      key,
      x,
      y: 0,
      kind,
      amount: 1,
      automatic: false,
    });

    const written = labelledGlyphs(
      [glyph("a", 0), glyph("b", 10), glyph("c", 31), glyph("d", 12, "carbs")],
      30
    );

    expect([...written].sort()).toEqual(["a", "c", "d"]);
  });
});

describe("paint order", () => {
  it("paints a track's fills under its lines and points, keeping the spec's order within each", () => {
    const t = track([
      layer({ id: "glucose", mark: "line" }),
      layer({ id: "tir", mark: "bars" }),
      layer({ id: "dots", mark: "points" }),
      layer({ id: "band", mark: "band" }),
      layer({ id: "iob", mark: "line" }),
    ]);

    expect(paintOrder(t).map((l) => l.id)).toEqual(["band", "tir", "glucose", "iob", "dots"]);
    expect(legend({ tracks: [t] }).map((e) => e.id)).toEqual([
      "glucose",
      "tir",
      "dots",
      "band",
      "iob",
    ]);
  });
});

describe("small multiples", () => {
  const band = { top: 0, bottom: 100, height: 100 };
  const panel = (glucoseValues: number[], iobUnit = "U") => ({
    tracks: [
      {
        id: "lane-glucose",
        height: 2,
        layers: [
          layer({ id: "g", rows: glucoseValues.map((glucose, i) => ({ time: i, glucose })) }),
          layer({
            id: "i",
            side: "right",
            unit: iobUnit,
            bindings: { x: "time", y: ["iob"] },
            fields: [time, { ...iob, unit: iobUnit }],
            rows: [{ time: 0, iob: 2 }],
          }),
        ],
      },
    ],
    thresholds: null,
  });

  it("gives every panel's side one scale across the panels when the unit is the same", () => {
    const shared = sharedValueExtents([panel([100, 140]), panel([90, 300])]);

    expect(shared["lane-glucose"].left).toEqual([0, 300]);
    const quiet = sideScales(panel([100, 140]).tracks[0], band, null, shared["lane-glucose"]);
    const loud = sideScales(panel([90, 300]).tracks[0], band, null, shared["lane-glucose"]);
    expect(quiet.left?.domain).toEqual(loud.left?.domain);
    expect(quiet.left?.domain[1]).toBeGreaterThanOrEqual(300);
  });

  it("keeps a side's own scale where the panels draw it in different units", () => {
    const shared = sharedValueExtents([panel([100], "U"), panel([100], "g")]);

    expect(shared["lane-glucose"].right).toBeUndefined();
    expect(shared["lane-glucose"].left).toEqual([0, 100]);
  });

  it("draws a scale from its own values when nothing is shared", () => {
    expect(sideScales(panel([100, 140]).tracks[0], band, null).left?.domain[1]).toBeLessThan(300);
  });
});

describe("a field with a highest value for its axis", () => {
  const band = { top: 10, bottom: 110, height: 100 };
  const basal = { name: "rate", label: "Basal", kind: "number" as const, unit: "U/h" };
  const basalTrack = (rates: number[], axisMax?: number, ...others: ReportLayer[]) =>
    track([
      layer({
        mark: "area",
        unit: "U/h",
        bindings: { x: "time", y: ["rate"] },
        fields: [time, { ...basal, axisMax }],
        rows: rates.map((rate, i) => ({ time: i, rate })),
      }),
      ...others,
    ]);
  const plain = sideScales(basalTrack([0.8, 1.5]), band, null).left!;

  it("scales to that value and cuts a higher one at the edge", () => {
    const left = sideScales(basalTrack([0.8, 1080, 1.5], 1.5), band, null).left!;

    expect(left.domain).toEqual(plain.domain);
    expect(left.toPixel(1.5)).toBeCloseTo(plain.toPixel(1.5));
    expect(left.toPixel(1.5)).toBeGreaterThan(band.top);
    expect(left.toPixel(1080)).toBe(band.top);
  });

  it("does not reach further than its rows", () => {
    expect(sideScales(basalTrack([0.8], 1.5), band, null).left!.domain).toEqual(
      sideScales(basalTrack([0.8]), band, null).left!.domain
    );
  });

  it("still reaches to a higher value of another field on the side", () => {
    const scheduled = layer({
      id: "s",
      unit: "U/h",
      bindings: { x: "time", y: ["scheduled"] },
      fields: [time, { ...basal, name: "scheduled" }],
      rows: [{ time: 0, scheduled: 2.4 }],
    });

    const left = sideScales(basalTrack([0.8, 1080], 0.8, scheduled), band, null).left!;

    expect(left.domain[1]).toBeCloseTo(2.4 * 1.08);
  });

  it("holds across panels that share a scale", () => {
    const cut = basalTrack([0.8, 1080], 0.8);
    const other = basalTrack([1.5]);
    const shared = sharedValueExtents([
      { tracks: [cut], thresholds: null },
      { tracks: [other], thresholds: null },
    ]);

    expect(shared.t.left).toEqual([0, 1.5]);
    const scale = sideScales(cut, band, null, shared.t).left!;
    expect(scale.domain).toEqual(sideScales(other, band, null, shared.t).left!.domain);
    expect(scale.toPixel(1080)).toBe(band.top);
  });
});

describe("event group hues", () => {
  it("are the engine's five group tokens in order, the sixth group again as the first", () => {
    expect(COHORT_HUES).toEqual([
      "var(--chart-1)",
      "var(--chart-3)",
      "var(--chart-2)",
      "var(--chart-4)",
      "var(--chart-5)",
    ]);
    expect(cohortBands(5).median).toBe(cohortBands(0).median);
    expect(new Set([0, 1, 2, 3, 4].map((i) => cohortBands(i).median)).size).toBe(5);
  });
});

describe("a steps layer", () => {
  const tir = {
    name: "timeInRangePercent",
    label: "Time in consensus range",
    kind: "percent" as const,
    unit: "%",
    color: "glucose-in-range" as const,
  };
  const start = { name: "start", label: "Start", kind: "time" as const };
  const end = { name: "end", label: "End", kind: "time" as const };
  const reached = { name: "reached", label: "Reached", kind: "time" as const };
  const steps = layer({
    mark: "steps",
    bindings: { start: "start", end: "end", y: ["timeInRangePercent"], reached: "reached" },
    unit: "%",
    fields: [start, end, tir, reached],
    rows: [
      { start: 300, end: 500, timeInRangePercent: 70, reached: null },
      { start: 100, end: 300, timeInRangePercent: 60, reached: 250 },
      { start: 600, end: 700, timeInRangePercent: null, reached: null },
    ],
  });

  it("holds each value from its start to its end, rises where the next step starts, and marks a reached step at its value", () => {
    const {
      steps: segments,
      risers,
      reached: marks,
    } = stepMarks(
      steps,
      (raw) => raw / 10,
      (v) => 100 - v
    );

    expect(segments.map((s) => [s.x1, s.x2, s.y])).toEqual([
      [10, 30, 40],
      [30, 50, 30],
    ]);
    expect(risers.map((r) => [r.x, r.y1, r.y2])).toEqual([[30, 40, 30]]);
    expect(marks.map((m) => [m.cx, m.cy, m.at, m.until])).toEqual([[25, 40, 250, 30]]);
    expect(segments[0].color).toBe("var(--glucose-in-range)");
  });

  it("keeps a reached mark's words before a riser only where the step after it is higher", () => {
    const lower = {
      ...steps,
      rows: [...steps.rows, { start: 500, end: 600, timeInRangePercent: 65 }],
    };
    lower.rows[0] = { ...lower.rows[0], reached: 450 };
    const { reached: marks } = stepMarks(
      lower,
      (raw) => raw / 10,
      (v) => 100 - v
    );
    expect(marks.map((m) => m.until)).toEqual([30, undefined]);
  });

  it("lies along its start, puts its values on its axis and is the step under the pointer", () => {
    expect(
      xExtent({ tracks: [track([steps])], window: { from: 0, to: 1000 }, xKind: "time" })
    ).toEqual([0, 1000]);
    expect(slots({ tracks: [track([steps])] })).toEqual([100, 300, 600]);
    expect(hasValues({ tracks: [track([steps])] })).toBe(true);
    expect(rowsAt(steps, 400, { tolerance: 0, markerTolerance: 0, gridded: false })).toEqual([
      steps.rows[0],
    ]);
    expect(
      paintOrder(track([steps, layer({ id: "p", mark: "points" })])).map((l) => l.mark)
    ).toEqual(["steps", "points"]);
    expect(tipEntries(steps, [steps.rows[0]], (v) => String(v)).map((e) => e.value)).toEqual([
      "70",
    ]);
  });
});

describe("the room over a step", () => {
  const band = { top: 10, bottom: 210, height: 200 };
  const steps = (value: number) =>
    layer({
      mark: "steps",
      bindings: { start: "start", end: "end", y: ["iob"] },
      fields: [iob],
      rows: [{ start: 0, end: 1, iob: value }],
    });
  const line = (value: number) =>
    layer({
      id: "l",
      bindings: { x: "time", y: ["iob"] },
      fields: [time, iob],
      rows: [{ time: 0, iob: value }],
    });
  const top = (layers: ReportLayer[], value: number, height = 200) =>
    sideScales(track(layers), { top: 10, bottom: 10 + height, height }, null).left!.toPixel(value) -
    10;

  it("keeps the highest step clear of the top, whether or not it is the highest value", () => {
    expect(top([steps(70), line(40)], 70)).toBeCloseTo(STEP_ROOM, 5);
    expect(top([steps(70), line(71)], 70)).toBeCloseTo(STEP_ROOM, 5);
  });

  it("leaves the scale of a step far under the top, and of a track with no step, as it is", () => {
    const plain = sideScales(track([line(90)]), band, null).left!.domain;
    expect(plain[1]).toBeCloseTo(97.2, 5);
    expect(sideScales(track([line(90), steps(40)]), band, null).left!.domain).toEqual(plain);
  });

  it("keeps a step in the lower half of a track too low for the room", () => {
    expect(top([steps(70)], 70, 30)).toBeCloseTo(15, 5);
  });

  it("keeps the one scale of panels that share it", () => {
    const shared = { left: [0, 100] as [number, number] };
    expect(sideScales(track([steps(100)]), band, null, shared).left!.domain).toEqual(
      sideScales(track([line(20)]), band, null, shared).left!.domain
    );
  });
});

describe("the words of a reached mark", () => {
  const mark = (cx: number, over: Partial<ReachedMark> = {}): ReachedMark => ({
    key: String(cx),
    cx,
    cy: 50,
    color: "",
    at: 0,
    ...over,
  });
  const reached = (date: string) => `Reached ${date}`;

  it("are over the mark, and inside the plot where the mark is near an edge", () => {
    expect(wordsWithin(100, "Reached", 200)).toMatchObject({ x: 100, anchor: "middle" });
    expect(wordsWithin(190, "Reached", 200)).toMatchObject({ x: 200, anchor: "end" });
    expect(wordsWithin(5, "Reached", 200)).toMatchObject({ x: 0, anchor: "start" });
    expect(wordsWithin(15, "Reached", 19)).toMatchObject({ x: 0, anchor: "start" });
  });

  it("end before the riser after the mark, and are the date alone where the room there is too short", () => {
    expect(reachedWords([mark(195, { until: 200 })], ["Nov 18"], reached, 400)).toEqual([
      { words: "Reached Nov 18", x: 196, anchor: "end" },
    ]);
    expect(reachedWords([mark(60, { until: 70 })], ["Nov 18"], reached, 400)).toEqual([
      { words: "Nov 18", x: 66, anchor: "end" },
    ]);
  });

  it("are the dates alone where two would meet as they are placed, not only where their marks are near", () => {
    const words = (marks: ReachedMark[], limit: number) =>
      reachedWords(marks, ["Nov 1", "Nov 18"], reached, limit).map((each) => each.words);
    expect(words([mark(100), mark(195)], 196)).toEqual(["Nov 1", "Nov 18"]);
    expect(words([mark(100), mark(195)], 400)).toEqual(["Reached Nov 1", "Reached Nov 18"]);
    expect(words([mark(100), mark(110, { cy: 80 })], 400)).toEqual([
      "Reached Nov 1",
      "Reached Nov 18",
    ]);
  });
});

describe("a chart's horizon", () => {
  const bindings = { start: "start", end: "end", y: ["glucose"], reached: "reached" };
  const steps = layer({
    mark: "steps",
    bindings,
    rows: [
      { start: 0, end: 400, glucose: 50, reached: 300 },
      { start: 400, end: 1000, glucose: 60, reached: null },
    ],
  });
  const line = layer({ id: "m", rows: [{ time: 1000, glucose: 54 }] });
  const panel = {
    id: "p",
    kind: "chart",
    status: "ok",
    summary: "",
    fields: [],
    rows: [],
    xKind: "time",
    window: { from: 0, to: 1000 },
    tracks: [track([line, steps])],
  } as ReportPanel;
  const horizon = { now: 1000, until: 1600, nowLabel: "Today" };

  it("runs the time axis and the step still in force on to its end, and leaves measured rows and ended steps alone", () => {
    const shown = withHorizon(panel, horizon);

    expect(xExtent(shown)).toEqual([0, 1600]);
    expect(shown.tracks[0].layers[1].rows).toEqual([
      { start: 0, end: 400, glucose: 50, reached: 300 },
      { start: 400, end: 1600, glucose: 60, reached: null },
    ]);
    expect(shown.tracks[0].layers[0].rows).toEqual(line.rows);
    expect(panel.window.to).toBe(1000);
  });

  it("changes nothing with no horizon, a horizon inside the range, or an axis that is not time", () => {
    expect(withHorizon(panel, undefined)).toBe(panel);
    expect(withHorizon(panel, { ...horizon, until: 1000 })).toBe(panel);
    const byHour = { ...panel, xKind: "time_of_day" } as ReportPanel;
    expect(withHorizon(byHour, horizon)).toBe(byHour);
  });

  it("holds a step's value from its start to its end, the later step's where two meet, and none outside them", () => {
    expect(stepValueAt(steps, 200)).toBe(50);
    expect(stepValueAt(steps, 400)).toBe(60);
    expect(stepValueAt(steps, 1000)).toBe(60);
    expect(stepValueAt(steps, 1001)).toBeNull();
    expect(stepValueAt(steps, -1)).toBeNull();
  });

  it("ends a line only where its last row is at the time, has a value and is one line", () => {
    expect(lineEnds(line, 1000).map((end) => end.value)).toEqual([54]);
    expect(lineEnds(line, 1001)).toEqual([]);
    const worded = { ...glucose, wordField: "sensorRange" };
    const rows = [{ time: 1000, glucose: 401, sensorRange: "HIGH" }];
    expect(lineEnds({ ...line, fields: [time, worded], rows }, 1000)[0].word).toBe("HIGH");
    expect(lineEnds({ ...line, rows: [{ time: 1000, glucose: null }] }, 1000)).toEqual([]);
    expect(lineEnds({ ...line, mark: "points" }, 1000)).toEqual([]);
    expect(lineEnds({ ...line, bindings: { ...line.bindings, series: "day" } }, 1000)).toEqual([]);
  });

  it("leaves a steps layer with no end field as it is", () => {
    const open = {
      ...panel,
      tracks: [
        track([
          layer({ mark: "steps", bindings: { start: "start", y: ["glucose"] }, rows: steps.rows }),
        ]),
      ],
    };
    expect(withHorizon(open, horizon).tracks[0].layers[0].rows).toEqual(steps.rows);
  });
});

describe("a host's layer colours", () => {
  const measure = layer({ id: "m", color: "insulin-bolus", rows: [{ time: 1, glucose: 54 }] });
  const goal = layer({
    id: "g",
    mark: "steps",
    color: "carbs",
    rows: [{ start: 0, end: 1, glucose: 60 }],
  });
  const panel = {
    id: "p",
    kind: "chart",
    status: "ok",
    summary: "",
    fields: [],
    rows: [],
    xKind: "time",
    window: { from: 0, to: 1 },
    tracks: [track([measure, goal])],
  } as ReportPanel;

  it("draws a named layer in the chart's ink for null, and in the colour given, and leaves an unnamed layer alone", () => {
    const inked = withLayerColors(panel, { g: null }).tracks[0].layers;
    expect(inked[0]).toBe(measure);
    expect(inked[1].color).toBeUndefined();
    expect(inked[1].fields.every((f) => f.color === undefined)).toBe(true);
    expect(inked[1].rows).toBe(goal.rows);

    const coloured = withLayerColors(panel, { m: "muted-foreground" }).tracks[0].layers;
    expect(coloured[0].color).toBe("muted-foreground");
    expect(coloured[0].fields.every((f) => f.color === undefined)).toBe(true);
    expect(coloured[1]).toBe(goal);
  });

  it("changes nothing with no colours, and does not change the panel it is given", () => {
    expect(withLayerColors(panel, undefined)).toBe(panel);
    withLayerColors(panel, { g: null });
    expect(goal.color).toBe("carbs");
    expect(goal.fields.some((f) => f.color !== undefined)).toBe(true);
  });
});

describe("a day's profile", () => {
  const hour = { name: "hour", label: "Hour", kind: "time_of_day" as const };
  const profile = (rows: ReportLayer["rows"], mark: ReportLayer["mark"] = "band") =>
    layer({
      mark,
      xKind: "time_of_day",
      bindings: { x: "hour", y: ["glucose"] },
      fields: [hour, glucose],
      rows,
    });

  it("runs on to midnight: its 00:00 rows again at 24:00", () => {
    const closed = closedDay(
      profile([
        { hour: 0, glucose: 110 },
        { hour: 60, glucose: 120 },
        { hour: 1380, glucose: 105 },
      ])
    );

    expect(closed.rows.at(-1)).toEqual({ hour: 1440, glucose: 110 });
  });

  it("closes each series of a line at midnight", () => {
    const rows = [
      { hour: 0, glucose: 110, series: "A" },
      { hour: 0, glucose: 90, series: "B" },
      { hour: 1380, glucose: 100, series: "A" },
    ];

    const closed = closedDay(profile(rows, "line"));

    expect(closed.rows.filter((r) => r.hour === 1440).map((r) => r.series)).toEqual(["A", "B"]);
  });

  it("leaves a profile that ends at 24:00 already, or has no row at 00:00, as it is", () => {
    const ends = profile([
      { hour: 0, glucose: 110 },
      { hour: 1440, glucose: 112 },
    ]);
    const late = profile([{ hour: 60, glucose: 120 }]);

    expect(closedDay(ends)).toBe(ends);
    expect(closedDay(late)).toBe(late);
  });

  it("leaves other axes and marks as they are", () => {
    const bars = profile([{ hour: 0, glucose: 110 }], "bars");
    const timed = { ...profile([{ hour: 0, glucose: 110 }]), xKind: "time" as const };

    expect(closedDay(bars)).toBe(bars);
    expect(closedDay(timed)).toBe(timed);
  });
});

describe("a field whose rows say where a run starts", () => {
  const field = { ...glucose, runField: "startsRun" };
  const at = (minute: number, startsRun?: "yes") => ({
    time: minute * 60_000,
    glucose: 100,
    iob: 1,
    startsRun,
  });
  const rows = [at(60, "yes"), at(65), at(0), at(5), at(120, "yes")];
  const px = (raw: number) => raw / 60_000;
  const y = (value: number) => value;
  const subpaths = (path: string) => path.split("M").length - 1;

  it("breaks its line and its area before each, whatever the rows' order", () => {
    expect(subpaths(linePath(rows, "time", field, px, y))).toBe(3);
    expect(subpaths(areaPath(rows, "time", 0, field, px, y))).toBe(3);
  });

  it("leaves the line of another field of the rows whole", () => {
    expect(subpaths(linePath(rows, "time", iob, px, y))).toBe(1);
  });

  it("draws a dot for the run too short for a line", () => {
    expect(loneRunMarks(rows, "time", field, px, y)).toEqual([
      { key: 7_200_000, cx: 120, cy: 100 },
    ]);
    expect(loneRunMarks(rows, "time", glucose, px, y)).toEqual([]);
  });

  it("draws dots for a run whose line is shorter than a dot is wide, until it is zoomed in", () => {
    const twoMinutesPerPixel = (raw: number) => raw / 120_000;

    expect(loneRunMarks(rows, "time", field, twoMinutesPerPixel, y).map((d) => d.key)).toEqual(
      [0, 5, 60, 65, 120].map((minute) => minute * 60_000)
    );
  });
});

describe("a step field with rows that have no value", () => {
  const rows = [
    { time: 0, rate: 1 },
    { time: 20, rate: null },
    { time: 30, rate: 2 },
    { time: 40, rate: null },
    { time: 50, rate: null },
  ];
  const field = { name: "rate", label: "Rate", kind: "number", step: true } as ReportField;
  const same = (v: number) => v;

  it("holds each value to the row that ends it, and draws nothing past it", () => {
    expect(linePath(rows, "time", field, same, same)).toBe("M0,1L20,1L20,1M30,2L40,2L40,2");
    expect(areaPath(rows, "time", 0, field, same, same, true)).toBe(
      "M0,1L20,1L20,1L20,0L20,0L0,0ZM30,2L40,2L40,2L40,0L40,0L30,0Z"
    );
  });

  it("does not hold a field that is not a step", () => {
    expect(linePath(rows, "time", { ...field, step: false }, same, same)).toBe("M0,1ZM30,2Z");
  });
});
