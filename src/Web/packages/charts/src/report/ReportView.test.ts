import { createRawSnippet } from "svelte";
import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import type { ChartLabels } from "../labels.js";
import type { ReportViewLabels } from "./report-view-labels.js";
import { inkPattern } from "../print/patterns.js";
import { bandSets, barRects, legend as legendOf, panelTextures } from "./layered/layered-layout.js";
import ReportView from "./ReportView.svelte";
import type { ReportLayer, ReportPanel, ReportResult } from "./types.js";

const offset = { name: "offset", label: "Minutes from the event", kind: "offset" as const };
const glucose = {
  name: "glucose",
  label: "Glucose",
  kind: "number" as const,
  unit: "mg/dL",
  color: "glucose-in-range" as const,
};

function layer(id: string, values: number[]): ReportLayer {
  return {
    id,
    title: id,
    mark: "line",
    bindings: { x: "offset", y: ["glucose"] },
    xKind: "offset",
    unit: "mg/dL",
    side: "left",
    status: "ok",
    window: { from: 0, to: 1 },
    fields: [offset, glucose],
    rows: values.map((v, i) => ({ offset: i * 5, glucose: v })),
  };
}

function panel(id: string, layers: ReportLayer[]): ReportPanel {
  return {
    id,
    title: id,
    kind: "chart",
    status: "ok",
    window: { from: 0, to: 1 },
    fields: [],
    rows: [],
    xKind: "offset",
    tracks: [{ id: "lane-glucose", height: 2, layers }],
    summary: "",
    facts: [{ label: "Events", value: "12" }],
    sentence: "Each event from 60 minutes before to 300 minutes after it.",
  };
}

function report(panels: ReportPanel[]): ReportResult {
  return { spec: { version: 1 }, units: "mg/dl", panels, summary: "" };
}

const labels: ReportViewLabels = {
  // The chart's words are read only by treatment markers, which these panels do not have.
  chart: {} as ChartLabels,
  noData: "No data",
  fullSummary: "Full summary",
};

const format = { locale: "en", hour12: false };

function html(props: Partial<Parameters<typeof ReportView>[1]> & { report: ReportResult }): string {
  return render(ReportView, { props: { format, labels, ...props } }).body;
}

const two = report([panel("a", [layer("low", [100, 110]), layer("high", [120, 130])])]);

describe("a report view", () => {
  it("opens a panel's full summary with an arrow of its own, not the browser's", () => {
    const summarised = report([
      {
        ...panel("a", [layer("low", [100, 110])]),
        sentence: "Short.",
        summary: "The whole of it.",
      },
    ]);
    const summary = html({ report: summarised }).match(/<summary[\s\S]*?<\/summary>/)?.[0] ?? "";

    expect(summary).toContain("Full summary");
    expect(summary).toContain("list-none");
    expect(summary).toContain("group-open:rotate-90");
  });

  it("draws each chart's legend and each panel's facts by default", () => {
    const body = html({ report: two });

    expect(body).toContain('data-testid="report-legend"');
    expect(body).toContain('data-testid="report-facts"');
  });

  it("writes a fact's numbers in the viewer's format, in its value and in its note", () => {
    const facts = [
      {
        label: "Reservoir",
        value: "118.5",
        valueParts: [{ number: 118.5, minPlaces: 0, maxPlaces: 1 }],
        unit: "U",
        note: "lowest 42.5 U",
        noteParts: [
          { text: "lowest " },
          { number: 42.5, minPlaces: 0, maxPlaces: 1 },
          { text: " U" },
        ],
      },
    ];
    const shown = report([{ ...panel("a", [layer("low", [100, 110])]), facts }]);

    expect(html({ report: shown })).toContain("118.5");
    const german = html({ report: shown, format: { locale: "de-DE", hour12: false } });
    expect(german).toContain("118,5");
    expect(german).toContain("lowest 42,5 U");
  });

  it("draws no heading for an untitled chart, so its section is not labelled by an empty one", () => {
    const body = html({
      report: report([{ ...panel("a", [layer("low", [100, 110])]), title: null }]),
    });

    expect(body).not.toContain('id="panel-a"');
    expect(body).not.toContain('aria-labelledby="panel-a"');
    expect(html({ report: two })).toContain('aria-labelledby="panel-a"');
  });

  it("leaves out the legend and the facts when the host shows them itself", () => {
    const body = html({ report: two, legend: false, facts: false });

    expect(body).not.toContain('data-testid="report-legend"');
    expect(body).not.toContain('data-testid="report-facts"');
    expect(body).toContain('data-testid="report-layered-chart"');
  });

  const grouped = (p: ReportPanel, group: string): ReportPanel => ({ ...p, group });

  it("stacks panels without a group, and lays out a run of one group as a grid of small charts", () => {
    const a = panel("a", [layer("g", [100, 140])]);
    const b = panel("b", [layer("g", [90, 300])]);
    const stack = html({ report: report([a, b]) });
    const grid = html({ report: report([grouped(a, "events"), grouped(b, "events")]) });

    expect(stack).not.toContain('data-layout="multiples"');
    expect(grid).toContain('data-layout="multiples"');
    expect(grid).toContain('data-group="events"');
    expect(grid).toMatch(/class="grid[^"]*@2xl:grid-cols-2/);
    const heights = (body: string) =>
      [...body.matchAll(/--plot-height: (\d+)px/g)].map((m) => Number(m[1]));
    expect(Math.max(...heights(grid))).toBeLessThan(Math.min(...heights(stack)) / 2);
  });

  it("lays out only consecutive panels of one group together, each run with its own scale", () => {
    const body = html({
      report: report([
        grouped(panel("a1", [layer("g", [100])]), "a"),
        grouped(panel("a2", [layer("g", [400])]), "a"),
        panel("lone", [layer("g", [100])]),
        grouped(panel("b1", [layer("g", [100])]), "b"),
        grouped(panel("b2", [layer("g", [120])]), "b"),
      ]),
    });

    expect(body.match(/data-testid="report-group"/g)).toHaveLength(2);
    expect(body.match(/data-layout="multiples"/g)).toHaveLength(2);
    // The lone panel is full size, between the two grids.
    expect(body.indexOf('id="panel-lone"')).toBeGreaterThan(body.indexOf('data-group="a"'));
    expect(body.indexOf('id="panel-lone"')).toBeLessThan(body.indexOf('data-group="b"'));
  });

  it("does not break a small chart across printed pages", () => {
    const body = html({
      report: report([
        grouped(panel("a", [layer("g", [100])]), "g"),
        grouped(panel("b", [layer("g", [120])]), "g"),
      ]),
    });

    expect(
      body.match(/class="[^"]*break-inside-avoid[^"]*" data-testid="report-panel"/g)
    ).toHaveLength(2);
  });

  it("says a sentence every small multiple shares once, under the grid", () => {
    const a = panel("a", [layer("g", [100])]);
    const b = panel("b", [layer("g", [120])]);

    expect(html({ report: report([a, b]) }).match(/data-testid="report-sentence"/g)).toHaveLength(
      2
    );
    expect(
      html({ report: report([grouped(a, "g"), grouped(b, "g")]) }).match(
        /data-testid="report-sentence"/g
      )
    ).toHaveLength(1);
  });

  it("draws only the drawings, figures and warnings when embedded in a host's page", () => {
    const titled: ReportResult = {
      ...report([
        {
          ...panel("a", [layer("g", [100])]),
          context: "Last 14 days",
          summary: "The long summary.",
        },
      ]),
      spec: { version: 1, title: "Ambulatory glucose profile" },
      warnings: ["Two days have no readings."],
    };

    const body = html({ report: titled, embedded: true });
    const full = html({ report: titled });

    expect(body).toContain('data-testid="report-layered-chart"');
    expect(body).toContain('data-testid="report-facts"');
    expect(body).toContain("Two days have no readings.");
    for (const text of [
      "Ambulatory glucose profile",
      'id="panel-a"',
      'data-testid="report-context"',
      'data-testid="report-sentence"',
      'data-testid="report-summary"',
    ])
      expect(body).not.toContain(text);
    for (const text of [
      "Ambulatory glucose profile",
      'id="panel-a"',
      'data-testid="report-context"',
      'data-testid="report-sentence"',
      'data-testid="report-summary"',
    ])
      expect(full).toContain(text);
  });

  it("says a figure's word in place of its number and unit in a tile", () => {
    const tiles: ReportPanel = {
      id: "tiles",
      title: "Statistics",
      kind: "stat_tiles",
      status: "ok",
      window: { from: 0, to: 1 },
      tracks: [],
      fields: [
        { name: "median", label: "Median", kind: "number", unit: "mg/dL", wordField: "word" },
      ],
      rows: [{ median: 401, word: "HIGH" }],
      summary: "",
    };

    const body = html({ report: report([tiles]) });

    expect(body).toContain("HIGH");
    expect(body).not.toMatch(/401|mg\/dL/);
  });

  it("draws the no-change mark for an unchanged figure, and no bar for one without a value", () => {
    const row = { group: "Variability and risk", unit: "mg/dL" };
    const body = html({
      report: report([
        {
          id: "comparison",
          title: "Comparison",
          kind: "comparison",
          status: "ok",
          window: { from: 0, to: 1 },
          tracks: [],
          fields: [],
          rows: [
            { ...row, metric: "sd", label: "SD", a: 40, b: 40, delta: 0, direction: "flat" },
            { ...row, metric: "mage", label: "MAGE", a: 80, b: null, delta: null, direction: null },
          ],
          summary: "",
        },
      ]),
    });

    const rows = body.split('data-testid="comparison-row"').slice(1);
    expect(rows).toHaveLength(2);
    expect(rows[0]).toContain('data-bar="flat"');
    expect(rows[1]).not.toContain("data-bar");
    expect(rows[1]).toContain("No data");
    expect(rows[1]).toContain("–");
    expect(rows[1]).toContain('data-verdict=""');
  });

  it("writes a comparison's figures in the host's words where it gives them, and its own elsewhere", () => {
    const field = (name: string, label: string, kind: "category" | "number") => ({
      name,
      label,
      kind,
    });
    const comparison: ReportPanel = {
      id: "comparison",
      title: "Comparison",
      kind: "comparison",
      status: "ok",
      window: { from: 0, to: 1 },
      tracks: [],
      fields: [
        field("metric", "Metric", "category"),
        field("group", "Group", "category"),
        field("label", "Figure", "category"),
        { ...field("a", "Before", "number"), wordField: "aSensorRange" },
        field("b", "After", "number"),
        field("delta", "Change", "number"),
      ],
      rows: [
        {
          metric: "icr",
          group: "Insulin and carbs",
          label: "Carb ratio",
          a: 10,
          b: 12.5,
          delta: 2.5,
          unit: "g/U",
          direction: "neither",
        },
        {
          metric: "mean",
          group: "Overview",
          label: "Mean glucose",
          a: 150.25,
          b: 140,
          delta: -10.25,
          unit: "mg/dL",
          direction: "down",
        },
        {
          metric: "median",
          group: "Overview",
          label: "Median glucose",
          a: 401,
          aSensorRange: "HIGH",
          b: 301,
          delta: null,
          unit: "mg/dL",
          direction: null,
        },
        {
          metric: "inRange",
          group: "Overview",
          label: "In range",
          a: 60,
          b: 65.5,
          delta: 5.5,
          unit: "%",
          direction: "up",
        },
      ],
      summary: "",
    };
    const seen: string[] = [];

    const body = html({
      report: report([comparison]),
      comparisonFigureText: (figure) => {
        seen.push(`${figure.metric} ${figure.unit} ${figure.a} ${figure.b} ${figure.delta}`);
        return figure.metric === "icr"
          ? { a: "1:10", b: "1:12.5", delta: "+0.2 U/10g" }
          : undefined;
      },
    });

    expect(seen).toEqual([
      "icr g/U 10 12.5 2.5",
      "mean mg/dL 150.25 140 -10.25",
      "median mg/dL 401 301 null",
      "inRange % 60 65.5 5.5",
    ]);
    expect(body).toContain("HIGH");
    expect(body).not.toContain("401");
    for (const text of [
      "1:10",
      "1:12.5",
      "+0.2 U/10g",
      "150 mg/dL",
      "140 mg/dL",
      "−10 mg/dL",
      "65.5%",
      "+5.5 pp",
      "Before",
      "After",
    ])
      expect(body).toContain(text);
    expect(body).not.toContain("10 g/U");
  });

  it("heads each panel with the host's words in place of the engine's title", () => {
    const panels = report([panel("engine name", [layer("g", [100])])]);
    const heading = createRawSnippet((p: () => ReportPanel) => ({
      render: () => `<span>Group A: ${p().id.length} letters</span>`,
    }));

    const body = html({ report: panels, heading });

    expect(body).toContain("Group A: 11 letters");
    expect(body).not.toMatch(/>engine name</);
  });
});

describe("a series the result textures", () => {
  const day = { name: "day", label: "Day", kind: "day" as const };
  const total = {
    name: "total",
    label: "Total insulin",
    kind: "number" as const,
    unit: "U",
    color: "insulin-bolus" as const,
  };
  const bolus = {
    name: "bolus",
    label: "Total bolus",
    kind: "number" as const,
    unit: "U",
    color: "insulin-bolus" as const,
  };

  function bars(id: string, field: typeof total, texture?: string): ReportLayer {
    return {
      id,
      title: field.label,
      mark: "bars",
      bindings: { x: "day", y: [field.name] },
      xKind: "day",
      unit: "U",
      side: "left",
      status: "ok",
      window: { from: 0, to: 1 },
      fields: [day, texture ? { ...field, texture } : field],
      rows: [0, 1, 2].map((i) => ({ day: Date.UTC(2026, 0, 1 + i), [field.name]: 10 + i })),
    };
  }

  const insulin = report([
    {
      ...panel("daily", [bars("total", total), bars("bolus", bolus, "cat-2")]),
      xKind: "day",
      window: { from: Date.UTC(2026, 0, 1), to: Date.UTC(2026, 0, 4) },
    },
  ]);

  it("hatches the later of two bars of one colour, and only that one", () => {
    const [plain, hatched] = insulin.panels[0].tracks[0].layers;
    const rects = (l: ReportLayer) =>
      barRects(
        l,
        (v) => (v - Date.UTC(2026, 0, 1)) / 1e6,
        (v) => 100 - v,
        300
      );

    expect(rects(plain).map((r) => r.texture)).toEqual([null, null, null]);
    expect(rects(hatched).map((r) => r.texture)).toEqual(["cat-2", "cat-2", "cat-2"]);
    expect(rects(hatched).map((r) => r.color)).toEqual(rects(plain).map((r) => r.color));
    expect(panelTextures(insulin.panels[0])).toEqual(["cat-2"]);
    // cat-2 is a back slash at a gap of 6; layerchart draws a positive turn as one.
    expect(inkPattern("cat-2")).toEqual(
      expect.objectContaining({
        id: "chart-ink-cat-2",
        size: 6,
        lines: [expect.objectContaining({ rotate: 45 })],
      })
    );
    expect(inkPattern("in-range")).toBeNull();
  });

  it("hatches a band by its layer's or its fields' texture, and the legend says so", () => {
    const band: ReportLayer = {
      ...layer("wide", [100]),
      mark: "band",
      bindings: { x: "offset", y: ["glucose"], edges: ["glucose", "glucose"] },
      texture: "cat-3",
    };

    expect(bandSets(band).map((s) => s.texture)).toEqual(["cat-3"]);
    expect(legendOf({ tracks: [{ id: "t", height: 1, layers: [band] }] })[0].texture).toBe("cat-3");
    expect(bandSets(layer("plain", [100]))[0].texture).toBeNull();
  });

  it("shows the same hatch in the legend's swatch", () => {
    const body = html({ report: insulin });
    const legend = body.slice(body.indexOf('data-testid="report-legend"'));

    expect(legend).toMatch(/data-texture="cat-2"/);
    expect(legend).toContain("repeating-linear-gradient");
  });

  it("ignores a texture name this build does not know", () => {
    const body = html({
      report: report([
        { ...panel("daily", [bars("bolus", bolus, "no-such-texture")]), xKind: "day" },
      ]),
    });

    expect(body).not.toContain("data-texture=");
    expect(body).not.toContain("<pattern");
  });
});
