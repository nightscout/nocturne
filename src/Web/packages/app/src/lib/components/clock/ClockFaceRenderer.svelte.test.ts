import { render } from "vitest-browser-svelte";
import { tick } from "svelte";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import {
  NotificationUrgency,
  type ChartOptionsDto,
  TrackerCategory,
  type ClockFaceConfig,
  type ClockFaceData,
} from "#lib/api/index.js";
import { GlucoseStatus } from "@nocturne/api-client";
import { page } from "vitest/browser";
import type { ClockGlucoseSource } from "#lib/stores/realtime-store.svelte.js";
import { chartLineColorMode, glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { formatLocale } from "#lib/utils/formatting.js";
import { transformChartData } from "@nocturne/charts/core";
import { servedChartOptions } from "#lib/test-fixtures/served-chart-options.js";
import type { ClockFaceDataSource } from "./clock-face-data.svelte";
import { shortElementName } from "#lib/clock-builder/labels.svelte.js";
import Harness from "./ClockFaceRendererHarness.test.svelte";

const served = vi.hoisted(() => ({ options: undefined as ChartOptionsDto | undefined }));

vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getChartOptions: () => remoteQuery(() => served.options) };
});

/** Defaults no web constant holds, so a face that reads them read them from the API. */
const SERVED_HOURS = 5;
const SERVED_MINUTES_AHEAD = 45;

const SITE = "0196c3a0-0000-7000-8000-000000000001";
const SENSOR = "0196c3a0-0000-7000-8000-000000000002";

const values: ClockFaceData = {
  iob: 1.2,
  trackers: [
    {
      definitionId: SITE,
      name: "Site",
      category: TrackerCategory.Cannula,
      urgency: NotificationUrgency.Info,
      shownFrom: { "": "2020-01-01T00:00:00Z" },
      hoursLeft: 52,
    },
    {
      definitionId: SENSOR,
      name: "Sensor",
      category: TrackerCategory.Sensor,
      urgency: NotificationUrgency.Warn,
      shownFrom: { "": "2020-01-01T00:00:00Z", warn: "2020-01-01T00:00:00Z" },
      hoursLeft: -3,
    },
  ],
};

const withValues: ClockFaceDataSource = {
  data: values,
  chart: null,
  predictions: null,
  chartError: null,
};

/** A chart window with the last hour of readings, as the chart endpoint serves it. */
const withChart: ClockFaceDataSource = {
  data: null,
  chart: transformChartData({
    maxBasalRate: 0,
    maxIob: 0,
    minIob: 0,
    maxCob: 0,
    glucoseData: Array.from({ length: 12 }, (_, i) => ({
      time: Date.now() - (12 - i) * 5 * 60_000,
      sgv: 100 + i * 5,
    })),
  }),
  predictions: null,
  chartError: null,
};

const sevenMinutesAgo = new Intl.RelativeTimeFormat(formatLocale(), {
  style: "narrow",
  numeric: "auto",
}).format(-7, "minute");

const config: ClockFaceConfig = {
  rows: [
    {
      elements: [
        { type: "sg", size: 40, style: { color: "dynamic" } },
        { type: "age", size: 14 },
        { type: "tracker", size: 14, definitionId: SITE, show: ["name", "remaining"] },
      ],
    },
  ],
  settings: { staleMinutes: 15 },
};

const reading: ClockGlucoseSource = {
  currentBG: 55,
  bgDelta: -3,
  direction: "Flat",
  lastUpdated: Date.now() - 7 * 60_000,
  demoMode: false,
};

const noReading: ClockGlucoseSource = {
  currentBG: null,
  bgDelta: null,
  direction: "",
  lastUpdated: null,
  demoMode: false,
};

/** Computed value of a CSS variable in the dark theme every face is drawn in. */
function cssColor(variable: string) {
  const scope = document.createElement("div");
  scope.className = "dark";
  const probe = document.createElement("div");
  probe.style.backgroundColor = `var(${variable})`;
  scope.append(probe);
  document.body.append(scope);
  const color = getComputedStyle(probe).backgroundColor;
  scope.remove();
  return color;
}

/** Relative luminance of a computed colour, 0 for black to 1 for white, read off a canvas. */
function luminance(color: string) {
  const context = document.createElement("canvas").getContext("2d")!;
  context.fillStyle = color;
  context.fillRect(0, 0, 1, 1);
  const [r, g, b] = [...context.getImageData(0, 0, 1, 1).data].slice(0, 3).map((c) => {
    const s = c / 255;
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

async function face(
  glucose: ClockGlucoseSource,
  faceConfig: ClockFaceConfig = config,
  faceData?: ClockFaceDataSource
) {
  const { container } = await render(Harness, { config: faceConfig, glucose, faceData });
  const rows = container.querySelector("[data-testid='clock-face-rows']");
  const spans = [...(rows?.querySelectorAll("span") ?? [])];
  return {
    text: rows?.textContent?.trim() ?? "",
    background: getComputedStyle(container.firstElementChild!).backgroundColor,
    glucoseColor: (value: string) => {
      const span = spans.find((s) => s.textContent?.trim() === value);
      expect(span, `no element rendering "${value}"`).toBeTruthy();
      return getComputedStyle(span!).color;
    },
  };
}

describe("ClockFaceRenderer", () => {
  beforeEach(() => {
    served.options = {
      ...servedChartOptions,
      defaultHours: SERVED_HOURS,
      defaultMinutesAhead: SERVED_MINUTES_AHEAD,
    };
  });

  it("shows a placeholder in the neutral colour when there is no reading", async () => {
    const { text, glucoseColor } = await face(noReading);

    expect(text).toContain("--");
    expect(text).not.toMatch(/\d/);
    expect(glucoseColor("--")).toBe(cssColor("--muted-foreground"));
  });

  it("shows the reading in the colour of the server's range", async () => {
    const { text, glucoseColor } = await face({
      ...reading,
      status: GlucoseStatus.Low,
    });

    expect(text).toContain("55 mg/dL");
    expect(text).toContain(sevenMinutesAgo);
    expect(glucoseColor("55 mg/dL")).toBe(cssColor("--glucose-low-text"));
  });

  it("colours the reading by the server's range, not by its value", async () => {
    const at75 = { ...reading, currentBG: 75 };

    expect((await face({ ...at75, status: GlucoseStatus.High })).glucoseColor("75 mg/dL")).toBe(
      cssColor("--glucose-high-text")
    );
    expect((await face({ ...at75, status: GlucoseStatus.InRange })).glucoseColor("75 mg/dL")).toBe(
      cssColor("--glucose-in-range-text")
    );
  });

  it("shows a reading the server has not classified in the neutral colour", async () => {
    expect((await face(reading)).glucoseColor("55 mg/dL")).toBe(cssColor("--muted-foreground"));
  });

  it("renders in the face's units, not the viewer's", async () => {
    const mmolFace: ClockFaceConfig = {
      ...config,
      settings: { ...config.settings, glucoseUnits: "mmol", timeFormat: "24" },
    };

    expect((await face(reading, mmolFace)).text).toContain("3.1 mmol/L");
  });

  it("draws a chart's axis ticks in the face's units, not the viewer's", async () => {
    glucoseUnits.current = "mg/dl";
    const chartFace: ClockFaceConfig = {
      rows: [{ elements: [{ type: "chart", hours: 3, width: 400, height: 200 }] }],
      settings: { glucoseUnits: "mmol" },
    };
    const { container } = await render(Harness, {
      config: chartFace,
      glucose: reading,
      faceData: withChart,
      showCharts: true,
    });

    await vi.waitFor(() => {
      const ticks = [...container.querySelectorAll(".lc-axis-tick-label")].map(
        (t) => t.textContent?.trim() ?? ""
      );
      expect(ticks.length).toBeGreaterThan(0);
      expect(ticks.some((t) => /^\d+\.\d$/.test(t))).toBe(true);
    });
  });

  describe("a chart whose read failed", () => {
    const FAILED = "The chart data could not be loaded.";
    const chartFace: ClockFaceConfig = {
      rows: [{ elements: [{ type: "chart", hours: 3, width: 400, height: 200 }] }],
    };

    async function chartOver(overrides: Partial<ClockFaceDataSource>) {
      const source = $state<{ -readonly [K in keyof ClockFaceDataSource]: ClockFaceDataSource[K] }>(
        {
          data: null,
          chart: null,
          predictions: null,
          chartError: null,
          ...overrides,
        }
      );
      const { container } = await render(Harness, {
        config: chartFace,
        glucose: reading,
        faceData: source,
        showCharts: true,
      });
      return { source, container };
    }

    it("shows the error when there is nothing to draw, and clears it on the next good read", async () => {
      const { source, container } = await chartOver({ chartError: FAILED });

      await expect.element(page.getByRole("alert")).toMatchTextContent(FAILED);

      source.chart = withChart.chart;
      source.chartError = null;
      await vi.waitFor(() => {
        expect(container.querySelector("[role='alert']")).toBeNull();
        expect(container.querySelectorAll(".lc-axis-tick-label").length).toBeGreaterThan(0);
      });
    });

    describe("on a background chart", () => {
      const row = (size: number) => ({ elements: [{ type: "sg", size }] });
      const behind = { elements: [{ type: "chart", chartConfig: { asBackground: true } }] };

      async function faceOf(rows: object[], width: number, screensaver = false) {
        const { container } = await render(Harness, {
          config: { rows: [...rows, behind] } as ClockFaceConfig,
          glucose: reading,
          faceData: {
            data: null,
            chart: null,
            predictions: null,
            chartError: FAILED,
          },
          showCharts: true,
          screensaver,
          faceClass: width === 800 ? "h-[480px] w-[800px]" : "h-[480px] w-[320px]",
        });
        const alert = await vi.waitFor(() => {
          const found = container.querySelector<HTMLElement>("[role='alert']");
          expect(found).not.toBeNull();
          return found!;
        });
        const elements = [...container.querySelectorAll("[data-testid='clock-face-rows'] span")];
        return { alert, elements };
      }

      const overlaps = (a: DOMRect, b: DOMRect) =>
        a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;

      it.each([
        ["one reading at 800 px", [row(40)], 800],
        ["one reading at 320 px", [row(40)], 320],
        ["three large rows", [row(135), row(135), row(135)], 800],
      ])("keeps the error off every element of a face with %s", async (_name, rows, width) => {
        const { alert, elements } = await faceOf(rows, width);

        expect(elements.length).toBeGreaterThan(0);
        for (const element of elements) {
          expect(overlaps(alert.getBoundingClientRect(), element.getBoundingClientRect())).toBe(
            false
          );
        }
      });

      it.each([
        ["when they overflow the face", [row(120), row(120), row(120), row(120)], false],
        ["on a screensaver face, which shrinks to its rows", [row(24)], true],
      ])("draws the rows over the error %s", async (_name, rows, screensaver) => {
        const { alert, elements } = await faceOf(rows, 800, screensaver);
        const last = elements.at(-1)!.getBoundingClientRect();
        const box = alert.getBoundingClientRect();
        expect(overlaps(box, last)).toBe(true);

        // A point where both boxes lie. The error ignores the pointer, so it is made to take
        // it for this read of what is on top.
        alert.style.pointerEvents = "auto";
        const top = document.elementFromPoint(
          (Math.max(box.left, last.left) + Math.min(box.right, last.right)) / 2,
          (Math.max(box.top, last.top) + Math.min(box.bottom, last.bottom)) / 2
        );

        expect(top).not.toBeNull();
        expect(alert.contains(top)).toBe(false);
        expect(top!.closest("[data-testid='clock-face-rows']")).not.toBeNull();
      });
    });

    it("shows no forecast error on a face whose forecast is missing", async () => {
      const { container } = await chartOver({ chart: withChart.chart });

      await vi.waitFor(() =>
        expect(container.querySelectorAll(".lc-axis-tick-label").length).toBeGreaterThan(0)
      );
      expect(container.querySelector("[role='alert']")).toBeNull();
      expect(container.querySelector(".fill-destructive")).toBeNull();
    });

    it("keeps drawing what it has when a later read fails", async () => {
      const { container } = await chartOver({ chart: withChart.chart, chartError: FAILED });

      await vi.waitFor(() =>
        expect(container.querySelectorAll(".lc-axis-tick-label").length).toBeGreaterThan(0)
      );
      expect(container.querySelector("[role='alert']")).toBeNull();
    });
  });

  it("draws a chart's axis ticks in the face's units, not the viewer's", async () => {
    glucoseUnits.current = "mg/dl";
    const mmolFace: ClockFaceConfig = {
      rows: [
        {
          elements: [
            { type: "chart", hours: 3 },
            { type: "sg", size: 40 },
          ],
        },
      ],
      settings: { glucoseUnits: "mmol" },
    };
    const { container } = await render(Harness, {
      config: mmolFace,
      glucose: reading,
      faceData: withChart,
      showCharts: true,
    });

    await vi.waitFor(() => {
      const ticks = [...container.querySelectorAll(".lc-axis-tick-label")].map(
        (t) => t.textContent?.trim() ?? ""
      );
      expect(ticks.length).toBeGreaterThan(0);
      expect(ticks.some((t) => /^\d+\.\d$/.test(t))).toBe(true);
    });
  });

  it.each([
    [
      "a chart",
      {
        type: "chart",
        hours: 3,
        width: 400,
        height: 200,
        chartConfig: { lineColorMode: "threshold" },
      },
    ],
    [
      "a background chart",
      {
        type: "chart",
        hours: 3,
        chartConfig: { asBackground: true, lineColorMode: "threshold" },
      },
    ],
  ] as const)("draws %s's glucose line in the face's line colour mode", async (_, element) => {
    chartLineColorMode.current = "continuous";
    const { container } = await render(Harness, {
      config: { rows: [{ elements: [element, { type: "sg", size: 40 }] }] },
      glucose: reading,
      faceData: withChart,
      showCharts: true,
    });

    await vi.waitFor(() => {
      const stopColors = [...container.querySelectorAll("linearGradient stop")].map((stop) =>
        stop.getAttribute("stop-color")
      );
      expect(stopColors).toContain("var(--glucose-in-range)");
    });
  });

  it("paints a muted element in the theme's muted foreground", async () => {
    const muted: ClockFaceConfig = {
      rows: [{ elements: [{ type: "age", size: 14, style: { color: "muted" } }] }],
      settings: config.settings,
    };

    expect((await face(reading, muted)).glucoseColor(sevenMinutesAgo)).toBe(
      cssColor("--muted-foreground")
    );
  });

  it("writes the reading in the ink of the range on a face filled with its colour", async () => {
    const { background, glucoseColor } = await face(
      { ...reading, status: GlucoseStatus.Low },
      { ...config, settings: { ...config.settings, bgColor: true } }
    );

    expect(background).toBe(cssColor("--glucose-low"));
    expect(glucoseColor("55 mg/dL")).toBe(cssColor("--glucose-low-foreground"));
  });

  it("does not paint the whole face with a colour nothing reported", async () => {
    const glucoseColored = { ...config, settings: { bgColor: true } };
    const fallback = cssColor("--background");

    expect((await face({ ...reading, status: GlucoseStatus.Low }, glucoseColored)).background).toBe(
      cssColor("--glucose-low")
    );
    expect((await face(reading, glucoseColored)).background).toBe(fallback);
    expect((await face(noReading, glucoseColored)).background).toBe(fallback);
  });

  it("shows the tracker the element names, with its time left", async () => {
    const text = (await face(reading, config, withValues)).text;

    expect(text).toContain("Site");
    expect(text).toContain("2d 4h left");
    expect(text).not.toContain("Sensor");
  });

  it("shows nothing for a tracker the API did not read, not a stand-in name", async () => {
    expect((await face(noReading)).text.replace(/\s+/g, " ")).toBe("--");
  });

  it("shows only the trackers at or above a trackers element's threshold", async () => {
    const trackersFace: ClockFaceConfig = {
      rows: [
        {
          elements: [
            {
              type: "trackers",
              size: 14,
              show: ["name", "remaining"],
              visibilityThreshold: "warn",
            },
          ],
        },
      ],
    };
    const text = (await face(reading, trackersFace, withValues)).text;

    expect(text).toContain("Sensor");
    expect(text).toContain("3h late");
    expect(text).not.toContain("Site");
  });

  const readsAtDefault: [string, ClockFaceConfig["rows"], ClockFaceData, string][] = [
    [
      "a forecast",
      [{ elements: [{ type: "forecast" }] }],
      {
        forecasts: [
          { minutesAhead: 30, mgdl: 150 },
          { minutesAhead: SERVED_MINUTES_AHEAD, mgdl: 160 },
        ],
      },
      "160",
    ],
    [
      "a summary",
      [{ elements: [{ type: "summary" }] }],
      {
        summaries: [
          { hours: 3, readings: 20, inRangePercent: 50 },
          { hours: SERVED_HOURS, readings: 20, inRangePercent: 80 },
        ],
      },
      "80% in range",
    ],
  ];

  it.each(readsAtDefault)(
    "reads %s that names no setting at the default the API serves",
    async (_name, rows, data, shown) => {
      const { text } = await face(
        reading,
        { rows, settings: {} },
        { data, chart: null, predictions: null, chartError: null }
      );

      expect(text).toContain(shown);
    }
  );

  it.each(readsAtDefault)(
    "shows nothing for %s that names no setting until the API has served its defaults",
    async (_name, rows, data) => {
      served.options = undefined;

      const { text } = await face(
        reading,
        { rows, settings: {} },
        { data, chart: null, predictions: null, chartError: null }
      );

      expect(text).not.toMatch(/\d+% in range|160|150/);
    }
  );

  it("draws no chart for an element that names no setting until the API has served its defaults", async () => {
    served.options = undefined;
    const { container } = await render(Harness, {
      config: {
        rows: [
          {
            elements: [
              { type: "text", text: "Beside the chart" },
              { type: "chart", width: 400, height: 200 },
            ],
          },
        ],
      },
      glucose: reading,
      faceData: withChart,
      showCharts: true,
    });

    await vi.waitFor(() => {
      expect(container.textContent).toContain("Beside the chart");
    });

    expect(container.querySelector("[data-testid='clock-face-rows'] svg")).toBeNull();
  });

  it("shows insulin on board from the face's values", async () => {
    const iobFace: ClockFaceConfig = { rows: [{ elements: [{ type: "iob", size: 20 }] }] };

    expect((await face(reading, iobFace, withValues)).text).toBe("1.2U");
    expect((await face(reading, iobFace)).text).toBe("");
  });

  it("draws a dark screen with light text in the light theme", async () => {
    document.documentElement.classList.remove("dark");
    const { background, glucoseColor } = await face(noReading);

    expect(background).toBe(cssColor("--background"));
    expect(luminance(background)).toBeLessThan(0.05);
    expect(glucoseColor("--")).toBe(cssColor("--muted-foreground"));
    expect(luminance(glucoseColor("--"))).toBeGreaterThan(0.3);
  });

  it("draws the face the screen shows in the editor, with the editor's controls around it", async () => {
    const iobFace: ClockFaceConfig = {
      rows: [
        {
          elements: [
            { type: "iob", size: 20 },
            { type: "sg", size: 40 },
          ],
        },
        { elements: [{ type: "time" }] },
      ],
    };
    const { container } = await render(Harness, {
      config: iobFace,
      glucose: reading,
      faceData: withValues,
      editing: true,
    });

    expect(container.querySelectorAll("[data-testid='edit-row']")).toHaveLength(2);
    const elements = [...container.querySelectorAll("[data-testid='edit-element']")];
    expect(elements.map((e) => e.textContent?.trim()).slice(0, 2)).toEqual(["1.2U", "55 mg/dL"]);
    expect(container.querySelector("[data-testid='edit-above']")).not.toBeNull();
    expect(container.querySelector("[data-testid='edit-below']")).not.toBeNull();
  });

  it("names an element that shows nothing in the editor, so it can be selected", async () => {
    const emptyFace: ClockFaceConfig = {
      rows: [
        { elements: [{ type: "iob" }, { type: "trackers" }, { type: "delta" }, { type: "sg" }] },
      ],
    };
    const { container } = await render(Harness, {
      config: emptyFace,
      glucose: noReading,
      editing: true,
    });

    const names = [...container.querySelectorAll("[data-testid='edit-element']")].map((e) =>
      e.textContent?.trim()
    );
    expect(names).toEqual(["IOB", "Trackers", "Delta", "--"]);
  });

  it("puts the editor's control over a background chart", async () => {
    const { container } = await render(Harness, {
      config: {
        rows: [
          { elements: [{ type: "chart", chartConfig: { asBackground: true } }, { type: "sg" }] },
        ],
      },
      glucose: reading,
      editing: true,
    });

    expect(container.querySelector("[data-testid='edit-background-chart']")).not.toBeNull();
    expect(container.querySelectorAll("[data-testid='edit-element']")).toHaveLength(1);
  });

  it("draws a chart from the face's chart window, without the realtime store", async () => {
    const { container } = await render(Harness, {
      config: { rows: [{ elements: [{ type: "chart", hours: 3, width: 400, height: 200 }] }] },
      glucose: reading,
      faceData: withChart,
      showCharts: true,
    });

    await vi.waitFor(() => {
      expect(container.querySelector("[data-testid='clock-face-rows'] svg path")).not.toBeNull();
    });
  });
});

describe("ClockFaceRenderer time", () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  const timeFace: ClockFaceConfig = {
    rows: [{ elements: [{ type: "time", size: 20 }] }],
    settings: { timeFormat: "24" },
  };
  const rowsText = (container: Element) =>
    container.querySelector("[data-testid='clock-face-rows']")?.textContent?.trim();

  it("moves the time on every second", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date(2026, 10, 30, 9, 59, 58));
    const { container } = await render(Harness, { config: timeFace, glucose: reading });
    expect(rowsText(container)).toBe("09:59");

    await vi.advanceTimersByTimeAsync(1_000);
    await tick();
    expect(rowsText(container)).toBe("09:59");

    await vi.advanceTimersByTimeAsync(1_000);
    await tick();
    expect(rowsText(container)).toBe("10:00");
  });

  it("shows a tracker the moment the clock passes its show time", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date("2026-11-30T10:00:00Z"));
    const trackerFace: ClockFaceConfig = {
      rows: [{ elements: [{ type: "tracker", size: 14, definitionId: SITE, show: ["name"] }] }],
    };
    const soon: ClockFaceDataSource = {
      data: {
        trackers: [
          {
            definitionId: SITE,
            name: "Site",
            category: TrackerCategory.Cannula,
            shownFrom: { "": "2026-11-30T10:00:02Z" },
          },
        ],
      },
      chart: null,
      predictions: null,
      chartError: null,
    };
    const { container } = await render(Harness, {
      config: trackerFace,
      glucose: reading,
      faceData: soon,
    });
    expect(rowsText(container)).not.toContain("Site");

    await vi.advanceTimersByTimeAsync(1_000);
    await tick();
    expect(rowsText(container)).not.toContain("Site");

    await vi.advanceTimersByTimeAsync(1_000);
    await tick();
    expect(rowsText(container)).toContain("Site");
  });

  it("holds no timer once it is gone", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    const screen = await render(Harness, { config: timeFace, glucose: reading });
    expect(vi.getTimerCount()).toBeGreaterThan(0);

    await screen.unmount();

    expect(vi.getTimerCount()).toBe(0);
  });
});

describe("ClockFaceRenderer live reading", () => {
  const fresh = (status?: GlucoseStatus): ClockGlucoseSource => ({
    ...reading,
    currentBG: 142,
    lastUpdated: Date.now() - 60_000,
    status,
  });

  it.each([
    [GlucoseStatus.UrgentLow, "Very low", "--glucose-very-low-text"],
    [GlucoseStatus.Low, "Low", "--glucose-low-text"],
    [GlucoseStatus.InRange, "In range", "--glucose-in-range-text"],
    [GlucoseStatus.High, "High", "--glucose-high-text"],
    [GlucoseStatus.UrgentHigh, "Very high", "--glucose-very-high-text"],
  ])(
    "speaks the reading with its %s range, colours the value with it, and shows no range text",
    async (status, label, color) => {
      await render(Harness, { config, glucose: fresh(status), announce: true });

      await expect
        .element(page.getByRole("status"))
        .toMatchTextContent(`142 mg/dL, trend stable, ${label}`);
      expect(page.getByText(label, { exact: true }).elements()).toHaveLength(0);
      const value = page.getByText("142 mg/dL", { exact: true });
      expect(getComputedStyle(value.element()).color).toBe(cssColor(color));
    }
  );

  it("waits for the server to classify the reading before speaking it", async () => {
    await render(Harness, { config, glucose: fresh(undefined), announce: true });

    await expect.element(page.getByRole("status")).toMatchTextContent("");
  });

  it("says nothing of a stale reading, and paints no range for it", async () => {
    const { container } = await render(Harness, {
      config: { ...config, settings: { ...config.settings, bgColor: true } },
      glucose: {
        ...fresh(GlucoseStatus.High),
        lastUpdated: Date.now() - 60 * 60_000,
      },
      announce: true,
    });

    await expect.element(page.getByRole("status")).toMatchTextContent("");
    const value = page.getByText("142 mg/dL", { exact: true });
    expect(getComputedStyle(value.element()).color).toBe(cssColor("--muted-foreground"));
    expect(getComputedStyle(container.firstElementChild!).backgroundColor).toBe(
      cssColor("--background")
    );
  });

  describe("the trend and the value of a reading", () => {
    const trendFace: ClockFaceConfig = {
      rows: [
        {
          elements: [
            { type: "sg", size: 40, style: { opacity: 0.8 } },
            { type: "arrow", size: 25 },
            { type: "delta", size: 14 },
          ],
        },
      ],
      settings: { staleMinutes: 15 },
    };
    const show = async (ageMinutes: number, editing = false) => {
      const { container } = await render(Harness, {
        config: trendFace,
        glucose: { ...reading, lastUpdated: Date.now() - ageMinutes * 60_000 },
        editing,
      });
      const rows = container.querySelector("[data-testid='clock-face-rows']")!;
      const value = page.getByText("55 mg/dL", { exact: true }).element();
      return {
        text: rows.textContent ?? "",
        arrows: rows.querySelectorAll("svg").length,
        opacity: Number(getComputedStyle(value).opacity),
        struck: getComputedStyle(value).textDecorationLine === "line-through",
      };
    };

    it("are all shown for a current one", async () => {
      const { text, ...rest } = await show(5);

      expect(text).toContain("-3 mg/dL");
      expect(rest).toEqual({ arrows: 1, opacity: 0.8, struck: false });
    });

    it("lose the arrow and the change, and fade the value, once it is stale", async () => {
      const { text, arrows, opacity, struck } = await show(40);

      expect(text.trim()).toBe("55 mg/dL");
      expect(arrows).toBe(0);
      expect(opacity).toBeCloseTo(0.48);
      expect(struck).toBe(true);
    });

    it("leave a name in the editor where the arrow and the change go", async () => {
      const { text } = await show(40, true);

      expect(text).toContain(shortElementName("arrow"));
      expect(text).toContain(shortElementName("delta"));
      expect(text).not.toContain("-3 mg/dL");
    });
  });

  it("holds no live region on a face that is only a preview", async () => {
    await render(Harness, { config, glucose: fresh(GlucoseStatus.High) });

    expect(page.getByRole("status").elements()).toHaveLength(0);
  });
});
