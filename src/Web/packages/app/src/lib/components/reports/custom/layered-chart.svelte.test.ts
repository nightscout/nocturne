import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { LayeredChart } from "@nocturne/charts";
import { readReport, type ReportPanel } from "@nocturne/charts/core";
import {
  bandsPanel,
  glucoseChartPanel,
  scatterPanel,
} from "#lib/server/report-image/report-image.fixtures.js";

const format = { locale: "en-GB", hour12: false, timeZone: "UTC" };

function panelOf(panel: unknown): ReportPanel {
  const report = readReport({
    spec: { version: 1 },
    units: "mg/dl",
    summary: "",
    warnings: [],
    panels: [panel],
  });
  if (!report) throw new Error("The fixture is not a report panel.");
  return report.panels[0];
}

const day = 86_400_000;
const goalFrom = Date.UTC(2026, 9, 1);

/**
 * A person's time in range goal as two steps, the first reached on 11 Oct, as the goals dataset
 * draws it.
 */
const goalStepsPanel = {
  id: "goal",
  title: "Time in range and its goal",
  kind: "chart",
  status: "ok",
  window: { from: goalFrom, to: goalFrom + 30 * day },
  fields: [],
  rows: [],
  xKind: "time",
  summary: "",
  tracks: [
    {
      id: "t1",
      height: 1,
      layers: [
        {
          id: "l1",
          title: "Goals: Time in consensus range",
          mark: "steps",
          bindings: { start: "start", end: "end", y: ["timeInRangePercent"], reached: "reached" },
          xKind: "time",
          unit: "%",
          side: "left",
          status: "ok",
          window: { from: goalFrom, to: goalFrom + 30 * day },
          fields: [
            { name: "start", label: "Start", kind: "time" },
            { name: "end", label: "End", kind: "time" },
            {
              name: "timeInRangePercent",
              label: "Time in consensus range",
              kind: "percent",
              unit: "%",
              color: "glucose-in-range",
            },
            { name: "reached", label: "Reached", kind: "time" },
          ],
          rows: [
            {
              start: goalFrom,
              end: goalFrom + 12 * day,
              timeInRangePercent: 50,
              reached: goalFrom + 10 * day,
            },
            {
              start: goalFrom + 12 * day,
              end: goalFrom + 30 * day,
              timeInRangePercent: 60,
              reached: null,
            },
          ],
        },
      ],
    },
  ],
};

describe("a layered chart on the page", () => {
  it("draws a goal as dashed steps, and a reached step as a filled mark with its date", async () => {
    await render(LayeredChart, { panel: panelOf(goalStepsPanel), format });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelectorAll('[data-testid="report-layer-step"]').length)
      .toBe(2);
    const steps = [...svg.querySelectorAll('[data-testid="report-layer-step"]')];
    expect(steps.every((step) => step.getAttribute("stroke-dasharray") === "6 4")).toBe(true);
    expect(svg.querySelectorAll('[data-testid="report-layer-reached"]').length).toBe(1);
    expect(svg.textContent).toContain("11 Oct");
  });

  it.each(["one axis", "a second axis"])(
    "puts the ticks of %s on the round times of the report's zone",
    async (axis) => {
      // 5:45 ahead of UTC, so the round times of no other clock are round there.
      const from = Date.parse("2026-10-01T00:00:00+05:45");
      const window = { from, to: from + day };
      const [track] = goalStepsPanel.tracks;
      const [layer] = track.layers;
      const rows = [{ start: from, end: from + day, timeInRangePercent: 50, reached: null }];
      const timed = { ...track, xKind: "time", layers: [{ ...layer, window, rows }] };
      const lags = {
        id: "t0",
        height: 1,
        xKind: "lag",
        layers: [
          {
            ...layer,
            id: "l0",
            mark: "line",
            xKind: "lag",
            bindings: { x: "lag", y: ["share"] },
            fields: [
              { name: "lag", label: "Lag", kind: "lag" },
              { name: "share", label: "Share", kind: "number" },
            ],
            rows: [
              { lag: 0, share: 1 },
              { lag: 60, share: 2 },
            ],
          },
        ],
      };

      await render(LayeredChart, {
        panel: panelOf({
          ...goalStepsPanel,
          window,
          tracks: axis === "one axis" ? [timed] : [lags, timed],
        }),
        format: { ...format, timeZone: "Asia/Kathmandu" },
      });

      const chart = page.getByTestId("report-layered-chart").element();
      const times = () =>
        Array.from(
          [...chart.querySelectorAll(".placement-bottom")].at(-1)?.querySelectorAll("text") ?? [],
          (t) => t.textContent ?? ""
        ).filter((t) => t.includes(":"));
      await expect.poll(() => times().length).toBeGreaterThan(1);
      expect(times().filter((t) => !t.endsWith(":00"))).toEqual([]);
    }
  );

  it("writes the host's words with a reached step's date", async () => {
    await render(LayeredChart, {
      panel: panelOf(goalStepsPanel),
      format,
      reachedText: (date: string) => `Reached ${date}`,
    });

    await expect
      .poll(() => page.getByTestId("report-layer-reached-date").elements()[0]?.textContent)
      .toBe("Reached 11 Oct");
  });

  it("leaves the dates alone where two reached steps are too near for the words", async () => {
    const near = structuredClone(goalStepsPanel);
    const rows = near.tracks[0].layers[0].rows;
    rows[1] = { ...rows[1], timeInRangePercent: rows[0].timeInRangePercent };
    rows[1].reached = Number(rows[0].reached) + 2 * day;
    await render(LayeredChart, {
      panel: panelOf(near),
      format,
      reachedText: (date: string) => `Reached ${date}`,
    });

    await expect
      .poll(() =>
        page
          .getByTestId("report-layer-reached-date")
          .elements()
          .map((each) => each.textContent)
      )
      .toEqual(["11 Oct", "13 Oct"]);
  });

  it("with a horizon, runs the axis on past the range, marks now, shades the time after it and runs the open step on", async () => {
    const now = goalFrom + 30 * day;
    await render(LayeredChart, {
      panel: panelOf(goalStepsPanel),
      format,
      horizon: {
        now,
        until: now + 30 * day,
        nowLabel: "Today",
        mark: { at: now + 30 * day, label: "Due 30 Nov" },
      },
    });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelectorAll('[data-testid="report-layer-step"]').length)
      .toBe(2);
    const plot = svg.querySelector('[data-testid="report-horizon"]')!;
    const rule = svg.querySelector('[data-testid="report-horizon-now"]')!;
    const shadedFrom = Number(plot.getAttribute("x"));
    expect(shadedFrom).toBeGreaterThan(0);
    expect(Number(rule.getAttribute("x1"))).toBeCloseTo(shadedFrom, 3);
    // The range is half of the axis, so the step still in force ends well to the right of now.
    const open = [...svg.querySelectorAll('[data-testid="report-layer-step"]')].at(-1)!;
    expect(Number(open.getAttribute("x2"))).toBeGreaterThan(shadedFrom * 1.5);
    expect(svg.querySelector('[data-testid="report-horizon-now-label"]')!.textContent).toBe(
      "Today"
    );
    expect(svg.querySelector('[data-testid="report-horizon-mark-label"]')!.textContent).toBe(
      "Due 30 Nov"
    );
    expect(
      Number(svg.querySelector('[data-testid="report-horizon-mark"]')!.getAttribute("x1"))
    ).toBeGreaterThan(shadedFrom * 1.5);
  });

  it("names a time before now inside the range, with its words clear of the word at now", async () => {
    const now = goalFrom + 30 * day;
    await render(LayeredChart, {
      panel: panelOf(goalStepsPanel),
      format,
      horizon: {
        now,
        until: now + 30 * day,
        nowLabel: "Today",
        mark: { at: now - day, label: "Due 30 Oct" },
      },
    });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark"]'))
      .not.toBeNull();
    const nowX = Number(
      svg.querySelector('[data-testid="report-horizon-now"]')!.getAttribute("x1")
    );
    const rule = Number(
      svg.querySelector('[data-testid="report-horizon-mark"]')!.getAttribute("x1")
    );
    const label = svg.querySelector('[data-testid="report-horizon-mark-label"]')!;
    expect(rule).toBeLessThan(nowX);
    expect(nowX - rule).toBeLessThan(28);
    expect(label.getAttribute("text-anchor")).toBe("end");
    expect(Number(label.getAttribute("x"))).toBeCloseTo(nowX - 28, 3);
  });

  it("names a time just after now with its words clear of the word at now", async () => {
    const now = goalFrom + 30 * day;
    await render(LayeredChart, {
      panel: panelOf(goalStepsPanel),
      format,
      horizon: {
        now,
        until: now + 30 * day,
        nowLabel: "Today",
        mark: { at: now + day, label: "Due 1 Nov" },
      },
    });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark"]'))
      .not.toBeNull();
    const nowX = Number(
      svg.querySelector('[data-testid="report-horizon-now"]')!.getAttribute("x1")
    );
    const label = svg.querySelector('[data-testid="report-horizon-mark-label"]')!;
    expect(label.getAttribute("text-anchor")).toBe("start");
    expect(Number(label.getAttribute("x"))).toBeCloseTo(nowX + 28, 3);
  });

  it("starts the words of a time near the left edge at its rule, so they are not cut off", async () => {
    const now = goalFrom + 30 * day;
    await render(LayeredChart, {
      panel: panelOf(goalStepsPanel),
      format,
      horizon: {
        now,
        until: now + 30 * day,
        nowLabel: "Today",
        mark: { at: goalFrom + day / 4, label: "Due 1 Oct 2026" },
      },
    });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark"]'))
      .not.toBeNull();
    const rule = Number(
      svg.querySelector('[data-testid="report-horizon-mark"]')!.getAttribute("x1")
    );
    const label = svg.querySelector('[data-testid="report-horizon-mark-label"]')!;
    expect(rule).toBeLessThan(20);
    expect(label.getAttribute("text-anchor")).toBe("start");
    expect(Number(label.getAttribute("x"))).toBeGreaterThanOrEqual(0);
    expect((label as SVGGraphicsElement).getBBox().x).toBeGreaterThanOrEqual(0);
  });

  it("draws a layer the host names in the colour the host gives, or in the chart's ink, and leaves the others", async () => {
    const both = structuredClone(goalStepsPanel);
    both.tracks[0].layers.push({ ...structuredClone(both.tracks[0].layers[0]), id: "l2" });
    const view = await render(LayeredChart, {
      panel: panelOf(both),
      format,
      layerColors: { l1: null },
    });

    const strokes = () =>
      [
        ...page
          .getByTestId("report-layered-chart")
          .element()
          .querySelectorAll('[data-testid="report-layer-step"]'),
      ].map((step) => step.getAttribute("stroke"));
    await expect.poll(() => strokes().length).toBe(4);
    expect(new Set(strokes())).toEqual(new Set(["var(--foreground)", "var(--glucose-in-range)"]));

    await view.rerender({
      panel: panelOf(both),
      format,
      layerColors: { l1: "muted-foreground", l2: "glucose-high" },
    });
    await expect
      .poll(() => new Set(strokes()))
      .toEqual(new Set(["var(--muted-foreground)", "var(--glucose-high)"]));
  });

  it("names a time after the end of the axis at the axis's end, with no rule", async () => {
    const now = goalFrom + 30 * day;
    await render(LayeredChart, {
      panel: panelOf(goalStepsPanel),
      format,
      horizon: {
        now,
        until: now + 30 * day,
        nowLabel: "Today",
        mark: { at: now + 400 * day, label: "Due 5 Dec 2027" },
      },
    });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelector('[data-testid="report-horizon-mark-label"]')?.textContent)
      .toBe("Due 5 Dec 2027");
    expect(svg.querySelector('[data-testid="report-horizon-mark"]')).toBeNull();
    const shaded = svg.querySelector('[data-testid="report-horizon"]')!;
    const end = Number(shaded.getAttribute("x")) + Number(shaded.getAttribute("width"));
    const label = svg.querySelector('[data-testid="report-horizon-mark-label"]')!;
    expect(label.getAttribute("text-anchor")).toBe("end");
    expect(Number(label.getAttribute("x"))).toBeCloseTo(end, 3);
  });

  it("names no time before the axis starts", async () => {
    const now = goalFrom + 30 * day;
    await render(LayeredChart, {
      panel: panelOf(goalStepsPanel),
      format,
      horizon: {
        now,
        until: now + 30 * day,
        nowLabel: "Today",
        mark: { at: goalFrom - day, label: "Due 30 Sep" },
      },
    });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect.poll(() => svg.querySelector('[data-testid="report-horizon-now"]')).not.toBeNull();
    expect(svg.querySelector('[data-testid="report-horizon-mark"]')).toBeNull();
    expect(svg.querySelector('[data-testid="report-horizon-mark-label"]')).toBeNull();
  });

  it("draws no horizon without one", async () => {
    await render(LayeredChart, { panel: panelOf(goalStepsPanel), format });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelectorAll('[data-testid="report-layer-step"]').length)
      .toBe(2);
    expect(svg.querySelector('[data-testid="report-horizon"]')).toBeNull();
  });

  it("draws every track, the marks of each layer and the axes of both sides, with a key of the layers", async () => {
    await render(LayeredChart, { panel: panelOf(glucoseChartPanel), format });

    const chart = page.getByTestId("report-layered-chart");
    await expect.element(chart).toHaveAttribute("data-tracks", "4");
    const svg = chart.element();
    await expect
      .poll(() => svg.querySelectorAll('[data-testid="report-layer-line"]').length)
      .toBeGreaterThanOrEqual(3);
    expect(svg.querySelectorAll('[data-testid="report-layer-area"]').length).toBe(1);
    expect(svg.querySelectorAll('[data-testid="report-layer-band"]').length).toBe(1);
    expect(svg.querySelectorAll('[data-testid="report-layer-span"]').length).toBe(2);
    expect(svg.textContent).toContain("40");
    await expect.element(page.getByTestId("report-legend")).toMatchTextContent("COB (g)");
  });

  it("marks a glucose axis at the glucose limits only, and the other axes at even steps", async () => {
    await render(LayeredChart, { panel: panelOf(glucoseChartPanel), format });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelectorAll(".lc-axis.placement-left").length)
      .toBeGreaterThan(1);
    const limits = ["54", "70", "180", "250"];
    const [basal, glucose] = [...svg.querySelectorAll(".lc-axis.placement-left")].map((axis) =>
      [...axis.querySelectorAll("text")]
        .map((text) => text.textContent?.trim() ?? "")
        .filter(Boolean)
    );
    expect(glucose).toContain("180");
    expect(glucose.every((label) => limits.includes(label))).toBe(true);
    expect(basal.length).toBeGreaterThan(0);
    expect(basal.some((label) => limits.includes(label))).toBe(false);
  });

  it("marks the glucose limits on a band side whose edges are not glucose-scaled, as the AGP's is", async () => {
    await render(LayeredChart, { panel: panelOf(bandsPanel), format });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelectorAll(".lc-axis.placement-left text").length)
      .toBeGreaterThan(0);
    const labels = [...svg.querySelectorAll(".lc-axis.placement-left text")]
      .map((text) => text.textContent?.trim() ?? "")
      .filter(Boolean);
    expect(labels).toContain("180");
    expect(labels.every((label) => ["54", "70", "180", "250"].includes(label))).toBe(true);
  });

  it("marks a glucose axis at even steps when it also plots a change in glucose", async () => {
    const glucose = glucoseChartPanel.tracks.find((t) => t.id === "glucose")!;
    const line = glucose.layers.find((l) => l.id === "glucose")!;
    const withChange = {
      ...glucoseChartPanel,
      tracks: [
        {
          ...glucose,
          layers: [
            ...glucose.layers,
            {
              ...line,
              id: "change",
              title: "Change",
              bindings: { x: "time", y: ["change"] },
              fields: [
                line.fields[0],
                {
                  name: "change",
                  label: "Glucose change",
                  kind: "number",
                  unit: "mg/dL",
                },
              ],
              rows: line.rows.map((row, i) => ({
                time: row.time,
                change: 40 * Math.sin(i / 10) - 20,
              })),
            },
          ],
        },
      ],
    };
    await render(LayeredChart, { panel: panelOf(withChange), format });

    const svg = page.getByTestId("report-layered-chart").element();
    await expect
      .poll(() => svg.querySelectorAll(".lc-axis.placement-left text").length)
      .toBeGreaterThan(0);
    const labels = [...svg.querySelectorAll(".lc-axis.placement-left text")]
      .map((text) => text.textContent?.trim() ?? "")
      .filter(Boolean);
    expect(labels.some((label) => !["54", "70", "180", "250"].includes(label))).toBe(true);
  });

  it("lists each layer's row at the slot under the pointer in one tooltip", async () => {
    await render(LayeredChart, { panel: panelOf(glucoseChartPanel), format });
    const chart = page.getByTestId("report-layered-chart");
    await expect.element(chart).toBeVisible();

    const box = chart.element().getBoundingClientRect();
    await userEvent.hover(chart, { position: { x: box.width / 2, y: box.height / 3 } });

    const tooltip = page.getByText("IOB", { exact: true }).last();
    await expect.element(tooltip).toBeVisible();
    const box2 = tooltip.element().closest(".shadow-md");
    expect(box2, "the tooltip's box").not.toBeNull();
    for (const label of [
      "Glucose",
      "Target range",
      "COB",
      "Basal",
      "Pump mode",
      "Automatic",
      "mg/dL",
      " g",
    ])
      expect(box2?.textContent, label).toContain(label);
    // A span's row names its own lane, not the layer that holds every lane.
    expect(box2?.textContent).not.toContain("Modes and overrides");
  });

  it("names the axis of a scatter under it", async () => {
    await render(LayeredChart, { panel: panelOf(scatterPanel), format });

    await expect.element(page.getByTestId("report-x-caption")).toMatchTextContent("IOB (U)");
    await expect
      .poll(
        () =>
          page
            .getByTestId("report-layered-chart")
            .element()
            .querySelectorAll('[data-testid="report-layer-point"]').length
      )
      .toBe(60);
  });

  it("takes the arrow keys as an application, and ends the reading on Escape without closing what holds it", async () => {
    const keysHint = "Use the left and right arrow keys to read the values.";
    await render(LayeredChart, { panel: panelOf(glucoseChartPanel), format, keysHint });
    const chart = page.getByRole("application");
    await expect.element(chart).toHaveAccessibleDescription(keysHint);

    let escapesOutside = 0;
    const count = (event: KeyboardEvent) => {
      if (event.key === "Escape") escapesOutside++;
    };
    document.addEventListener("keydown", count);
    try {
      (chart.element() as HTMLElement).focus();
      await userEvent.keyboard("{ArrowRight}");
      await expect
        .poll(() => document.querySelector('[aria-live="polite"]')?.textContent ?? "")
        .not.toBe("");
      await userEvent.keyboard("{Escape}");
      expect(escapesOutside).toBe(0);
      await expect
        .poll(() => document.querySelector('[aria-live="polite"]')?.textContent ?? "")
        .toBe("");
      // Not reading, Escape is the page's again: a dialog round the chart closes on it.
      await userEvent.keyboard("{Escape}");
      expect(escapesOutside).toBe(1);
    } finally {
      document.removeEventListener("keydown", count);
    }
  });
});

describe("a glucose layer with readings missing", () => {
  const hour = 3_600_000;
  const window = { from: 0, to: 24 * hour };
  const value = (name: string, more = {}) => ({
    name,
    label: name,
    kind: "number",
    unit: "mg/dL",
    color: "glucose-in-range",
    ...more,
  });
  const at = (hours: number, startsRun?: "yes") => ({
    time: hours * hour,
    glucose: 120,
    targetLow: 70,
    targetHigh: 180,
    set: "A",
    startsRun,
  });
  const panelWith = (mark: string, bindings: Record<string, unknown>) => ({
    id: "gaps",
    title: "Glucose",
    kind: "chart",
    status: "ok",
    window,
    fields: [],
    rows: [],
    xKind: "time",
    summary: "",
    tracks: [
      {
        id: "t",
        height: 1,
        layers: [
          {
            id: "l",
            title: "Glucose",
            mark,
            bindings: { x: "time", y: ["glucose"], ...bindings },
            xKind: "time",
            unit: "mg/dL",
            side: "left",
            status: "ok",
            window,
            fields: [
              { name: "time", label: "Time", kind: "time" },
              value("glucose", { glucoseScale: true, runField: "startsRun" }),
              value("targetLow"),
              value("targetHigh"),
              { name: "set", label: "Set", kind: "category" },
            ],
            rows: [at(1), at(2), at(10, "yes"), at(18, "yes"), at(19)],
          },
        ],
      },
    ],
  });

  it.each([
    ["line", {}],
    ["line", { series: "set" }],
    ["area", {}],
    ["band", { edges: ["targetLow", "targetHigh"] }],
  ])("draws a dot for the lone reading of a %s layer bound with %o", async (mark, bindings) => {
    await render(LayeredChart, { panel: panelOf(panelWith(mark, bindings)), format });

    await expect.poll(() => page.getByTestId("report-lone-reading").elements().length).toBe(1);
  });
});
