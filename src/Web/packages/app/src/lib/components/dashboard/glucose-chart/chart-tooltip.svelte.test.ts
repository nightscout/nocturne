import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import {
  createChartDataView,
  createLegendState,
  GlucoseChart,
  GlucoseChartView,
  type ChartDataView,
} from "@nocturne/charts";
import {
  BasalDeliveryOrigin,
  DeviceEventType,
  GLUCOSE_NEUTRAL_COLOR,
  StateSpanCategory,
  SystemEventType,
  transformChartData,
} from "@nocturne/charts/core";
import { glucoseChartLabels } from "./chart-labels.svelte";

const start = Date.UTC(2026, 9, 29, 6);
const MINUTE = 60_000;
const HOUR = 60 * MINUTE;
const range = { from: new Date(start), to: new Date(start + HOUR) };
const middle = start + HOUR / 2;

const shared = () => ({
  glucoseUnits: "mg/dl" as const,
  labels: glucoseChartLabels(),
  format: { locale: "en-US", hour12: true },
  heightClass: "h-[400px] w-[600px]",
  padding: { left: 0, right: 0, top: 8, bottom: 30 },
});

const readings = Array.from({ length: 13 }, (_, i) => ({
  time: start + i * 5 * MINUTE,
  sgv: [40, 60, 120, 200, 300][i % 5],
}));

type Data = Partial<Parameters<typeof transformChartData>[0]>;
const chartData = (data: Data = {}) =>
  transformChartData({
    maxBasalRate: 0,
    maxIob: 0,
    minIob: 0,
    maxCob: 0,
    glucoseData: readings,
    ...data,
  });

/** The tooltip at the middle of the plot. */
async function tooltipAtMiddle() {
  const plot = page.getByTestId("glucose-plot");
  await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
  const box = plot.element().getBoundingClientRect();
  return vi.waitFor(async () => {
    await userEvent.hover(plot, { position: { x: box.width / 2, y: box.height / 2 } });
    const tooltip = document.querySelector<HTMLElement>(".lc-tooltip-root");
    expect(tooltip?.textContent).toContain("Glucose");
    return tooltip!;
  });
}

describe("the chart tooltip's labels", () => {
  const everySpanShown = () => {
    const legend = createLegendState();
    legend.toggle("activitySpans");
    legend.toggle("overrideSpans");
    return legend;
  };
  const span = { id: "s", startMills: start, endMills: start + HOUR };

  it.each<[string, Data, string, string]>([
    [
      "a device event",
      { deviceEventMarkers: [{ time: middle, eventType: DeviceEventType.PumpBatteryChange }] },
      "Pump battery change",
      "PumpBatteryChange",
    ],
    [
      "a device event of an unknown type",
      { deviceEventMarkers: [{ time: middle, eventType: DeviceEventType.Unknown }] },
      "Unknown device event",
      "Unknown:",
    ],
    [
      "a system event",
      { systemEventMarkers: [{ id: "e", time: middle, eventType: SystemEventType.Info }] },
      "Information",
      "Info:",
    ],
    ["a pump mode", { pumpModeSpans: [{ ...span, state: "EaseOff" }] }, "Ease off", "EaseOff"],
    ["an override", { overrideSpans: [{ ...span, state: "EaseOff" }] }, "Ease off", "EaseOff"],
  ])("words %s in the app's language, not as its enum value", async (_, data, label, raw) => {
    const { container } = await render(GlucoseChart, {
      ...shared(),
      legend: everySpanShown(),
      xDomain: range,
      data: chartData(data),
    });

    const text = (await tooltipAtMiddle()).textContent!;
    expect(text).toContain(label);
    expect(text).not.toContain(raw);
    expect(container.textContent).not.toContain(raw);
  });

  it("asks for the name of an activity and of its state", async () => {
    await render(GlucoseChart, {
      ...shared(),
      labels: {
        ...glucoseChartLabels(),
        spanCategory: (category) => `[${category}]`,
        spanState: (state) => `(${state})`,
      },
      legend: everySpanShown(),
      xDomain: range,
      data: chartData({
        activitySpans: [{ ...span, id: "a", category: StateSpanCategory.Travel, state: "Rest" }],
      }),
    });

    const text = (await tooltipAtMiddle()).textContent!;
    expect(text).toContain("[Travel]");
    expect(text).toContain("(Rest)");
  });
});

describe("the chart tooltip's amounts", () => {
  const over = async (data: Data) => {
    await render(GlucoseChart, {
      ...shared(),
      legend: createLegendState(),
      xDomain: range,
      data: chartData({ maxBasalRate: 3, maxIob: 5, minIob: -2, maxCob: 60, ...data }),
    });
    return (await tooltipAtMiddle()).textContent!;
  };
  const onBoard = (iob: number | null, cob: number) => ({
    iobSeries: [{ timestamp: middle, value: iob }],
    cobSeries: [{ timestamp: middle, value: cob }],
  });

  it("gives the insulin and the carbs on board, and a meal, each its own amount and unit", async () => {
    const text = await over({ ...onBoard(2.5, 30), carbMarkers: [{ time: middle, carbs: 40 }] });

    expect(text).toMatch(/IOB:?\s*2\.50/);
    expect(text).toMatch(/COB:?\s*30g/);
    expect(text).toMatch(/Carbs:?\s*40g/);
  });

  it.each([
    [0, /IOB:?\s*0\.00/],
    [-0.8, /IOB:?\s*[-\u2212]0\.80/],
  ])("shows an IOB of %s", async (iob, row) => {
    expect(await over(onBoard(iob, 30))).toMatch(row);
  });

  it("shows no IOB while it is not known", async () => {
    const text = await over(onBoard(null, 30));

    expect(text).toContain("COB");
    expect(text).not.toContain("IOB");
  });

  it("gives a temp basal's own rate, and the schedule's beside it", async () => {
    const text = await over({
      basalSeries: [
        { timestamp: start, rate: 2, scheduledRate: 0.8, origin: BasalDeliveryOrigin.Algorithm },
      ],
    });

    expect(text).toMatch(/Auto basal:?\s*2\.00/);
    expect(text).toMatch(/Scheduled:?\s*0\.80/);
  });

  it("names a suspended pump's basal suspended", async () => {
    const text = await over({
      basalSeries: [
        { timestamp: start, rate: 0, scheduledRate: 0.8, origin: BasalDeliveryOrigin.Suspended },
      ],
    });

    expect(text).toMatch(/Suspended:?\s*0\.00/);
    expect(text).not.toMatch(/basal/i);
  });

  it.each([
    ["both ends of a range", 80, 120, /Temporary target:?\s*80\D120 mg\/dL/],
    ["a single value once", 100, 100, /Temporary target:?\s*100 mg\/dL/],
  ])("gives %s as the temporary target", async (_, low, high, row) => {
    const text = await over({
      temporaryTargetSpans: [{ id: "t", startMills: start, endMills: start + HOUR, low, high }],
    });

    expect(text).toMatch(row);
  });
});

describe("the chart tooltip over an insulin on board that counts an extended bolus whole", () => {
  const over = async (countedWhole: boolean) => {
    await render(GlucoseChart, {
      ...shared(),
      legend: createLegendState(),
      xDomain: range,
      data: chartData({
        maxIob: 5,
        iobSeries: [
          { timestamp: start, value: 4, extendedBolusCountedWhole: !countedWhole },
          { timestamp: middle, value: 3, extendedBolusCountedWhole: countedWhole },
        ],
      }),
    });
    return (await tooltipAtMiddle()).textContent!;
  };

  it("says so at the points that hold one", async () => {
    expect(await over(true)).toContain("Extended bolus: Counted as given all at once");
  });

  it("says nothing at the points that hold none", async () => {
    const text = await over(false);
    expect(text).toContain("IOB");
    expect(text).not.toContain("Counted as given all at once");
  });
});

describe("the chart tooltip over a temp basal set as a percentage", () => {
  const span = { id: "t", startMills: start, endMills: start + HOUR };
  const over = async (data: Data) => {
    await render(GlucoseChart, {
      ...shared(),
      legend: createLegendState(),
      xDomain: range,
      data: chartData({ maxBasalRate: 1, ...data }),
    });
    return (await tooltipAtMiddle()).textContent!;
  };

  it("shows the percentage beside the rate the pump reported", async () => {
    const text = await over({
      basalSeries: [
        { timestamp: start, rate: 0.4, scheduledRate: 1, origin: BasalDeliveryOrigin.Manual },
      ],
      tempBasalSpans: [{ ...span, metadata: { rate: 0.4, percent: 50 } }],
    });

    expect(text).toMatch(/Temp basal:?\s*0\.4/);
    expect(text).toMatch(/Percent:?\s*50%/);
  });

  it("names the percentage a temp basal when its rate is not known", async () => {
    const text = await over({
      basalSeries: [
        { timestamp: start, rate: 0.8, scheduledRate: 0.8, origin: BasalDeliveryOrigin.Inferred },
      ],
      tempBasalSpans: [{ ...span, metadata: { percent: 50 } }],
    });

    expect(text).toMatch(/Temp basal:?\s*50%/);
    expect(text).not.toContain("Percent");
  });

  it("shows no percentage for one set as a rate", async () => {
    const text = await over({
      basalSeries: [
        { timestamp: start, rate: 0.4, scheduledRate: 1, origin: BasalDeliveryOrigin.Manual },
      ],
      tempBasalSpans: [span],
    });

    expect(text).toMatch(/Temp basal:?\s*0\.4/);
    expect(text).not.toContain("%");
  });
});

describe("the chart over an extended bolus delivered as a temp basal", () => {
  const point = {
    timestamp: start,
    rate: 2.5,
    scheduledRate: 1,
    extendedBolusRate: 1.5,
    origin: BasalDeliveryOrigin.ExtendedBolus,
    fillColor: "insulin-extended-bolus",
    strokeColor: "insulin-extended-bolus",
  } as const;
  const draw = async (basalSeries: Data["basalSeries"]) =>
    render(GlucoseChart, {
      ...shared(),
      legend: createLegendState(),
      xDomain: range,
      data: chartData({ maxBasalRate: 3, basalSeries }),
    });
  const filled = (container: Element, color: string) =>
    container.querySelectorAll(`path[fill="var(--${color})"]`).length;

  it("names the bolus part and the basal under it", async () => {
    await draw([point]);

    const text = (await tooltipAtMiddle()).textContent!;
    expect(text).toMatch(/Extended bolus:?\s*1\.5/);
    expect(text).toMatch(/Basal:?\s*1(?!\.5)/);
    expect(text).not.toContain("Temp basal");
  });

  it("draws the bolus part and the schedule in their own colours, with a legend entry", async () => {
    const { container } = await draw([point, { ...point, timestamp: start + HOUR / 2 }]);

    await expect.element(page.getByText("Extended bolus")).toBeVisible();
    await expect.poll(() => filled(container, "insulin-extended-bolus")).toBe(1);
    expect(filled(container, "insulin-basal")).toBe(1);
  });

  const linked = {
    timestamp: start,
    rate: 1,
    scheduledRate: 1,
    origin: BasalDeliveryOrigin.Scheduled,
    fillColor: "insulin-basal",
    strokeColor: "insulin-basal",
    drawn: {
      rate: 2.5,
      extendedBolusRate: 1.5,
      origin: BasalDeliveryOrigin.ExtendedBolus,
      fillColor: "insulin-extended-bolus",
      strokeColor: "insulin-extended-bolus",
      countedByBolus: { treatmentId: "b", time: start + 5 * MINUTE, insulin: 5 },
    },
  } as const;
  const includes = /The bolus of 5\.00U at .+ includes the insulin above the scheduled basal/;

  it("draws one that a bolus counts as it draws any other", async () => {
    const paths = (container: Element) =>
      [...container.querySelectorAll('path[fill^="var(--insulin-"]')].map((p) => [
        p.getAttribute("fill"),
        p.getAttribute("d"),
        p.getAttribute("style"),
      ]);
    const { container, unmount } = await draw([point]);
    await expect.poll(() => filled(container, "insulin-extended-bolus")).toBe(1);
    const alone = paths(container);
    await unmount();

    const second = await draw([linked]);
    await expect.poll(() => paths(second.container)).toEqual(alone);
  });

  it("says in the details which bolus counts it, and only then", async () => {
    const { unmount } = await draw([linked]);
    const text = (await tooltipAtMiddle()).textContent!;
    expect(text).toMatch(/Extended bolus:?\s*1\.5/);
    expect(text).toMatch(includes);
    await unmount();

    await draw([point]);
    expect((await tooltipAtMiddle()).textContent).not.toMatch(includes);
  });

  it.each([
    [true, true, true],
    [false, true, false],
    [true, false, false],
  ])(
    "says at the marker that the basal area shows it (linked %s, basal shown %s)",
    async (extendedPartInBasal, basalShown, said) => {
      const legend = createLegendState();
      if (!basalShown) legend.toggle("basal");
      await render(GlucoseChart, {
        ...shared(),
        legend,
        xDomain: range,
        data: chartData({
          bolusMarkers: [{ time: middle, insulin: 5, treatmentId: "b", extendedPartInBasal }],
        }),
      });

      const text = (await tooltipAtMiddle()).textContent!;
      expect(text).toContain("5.00U");
      expect(text.includes("It is the same insulin.")).toBe(said);
    }
  );

  it("has no legend entry for a temp basal, nor for one no schedule splits", async () => {
    const { extendedBolusRate: _, scheduledRate: __, ...unsplit } = point;
    const { container } = await draw([
      { ...unsplit, fillColor: "insulin-temp-basal" },
      { ...unsplit, timestamp: start + HOUR / 2, fillColor: "insulin-temp-basal" },
    ]);

    await expect.poll(() => filled(container, "insulin-temp-basal")).toBe(1);
    await expect.element(page.getByText("Extended bolus")).not.toBeInTheDocument();
  });
});

describe("notes on the chart", () => {
  const note = { id: "n", time: middle, text: "Stressed", standsAlone: true };
  const linked = { id: "p", time: middle, text: "pizza", standsAlone: false };
  const draw = (data: Data, props: Record<string, unknown> = {}) =>
    render(GlucoseChart, { ...shared(), xDomain: range, data: chartData(data), ...props });
  const marks = () => page.getByTestId("note-marker");

  it("gives a mark to a note that stands alone, and none to one of a dose", async () => {
    await draw({ notes: [note, linked], carbMarkers: [{ time: middle, carbs: 45 }] });

    await expect.element(marks()).toBeVisible();
    expect(marks().elements()).toHaveLength(1);
  });

  it("shows the text and the writer of each in the details", async () => {
    await draw({
      notes: [{ ...note, author: "Anna" }, linked],
      carbMarkers: [{ time: middle, carbs: 45 }],
    });

    const text = (await tooltipAtMiddle()).textContent!;
    expect(text).toMatch(/Note from Anna:?\s*Stressed/);
    expect(text).toMatch(/Note:?\s*pizza/);
    expect(text).toMatch(/45\s?g/);
  });

  it("shows no note that is not near", async () => {
    await draw({ notes: [{ ...note, time: start }] });

    expect((await tooltipAtMiddle()).textContent).not.toContain("Stressed");
  });

  it.each([-8, 0, 8])(
    "opens the text %i px from the middle of a mark on a dense chart",
    async (offset) => {
      const from = start - 23 * HOUR;
      const dense = Array.from({ length: 289 }, (_, i) => ({
        time: from + i * 5 * MINUTE,
        sgv: 120,
      }));
      await draw(
        { notes: [note], glucoseData: dense },
        { xDomain: { from: new Date(from), to: range.to } }
      );
      await expect.element(marks()).toBeVisible();
      const box = marks().element().getBoundingClientRect();

      await userEvent.hover(marks(), {
        position: { x: box.width / 2 + offset, y: box.height / 2 },
      });

      await vi.waitFor(() => {
        const text = document.querySelector(".lc-tooltip-root")?.textContent;
        expect(text).toContain("Stressed");
        expect(text).toContain("120");
      });
    }
  );

  it("opens the text on a mark with no reading near", async () => {
    await draw({ notes: [note], glucoseData: [] });

    await userEvent.hover(marks());

    await vi.waitFor(() =>
      expect(document.querySelector(".lc-tooltip-root")?.textContent).toContain("Stressed")
    );
  });

  it("asks the host to open the note that is clicked", async () => {
    const onMarkerClick = vi.fn();
    await draw({ notes: [note] }, { onMarkerClick });

    await marks().click();

    expect(onMarkerClick).toHaveBeenCalledExactlyOnceWith("n", new Date(note.time));
  });

  it("prints no mark, since nobody can open its text on paper", async () => {
    await draw({ notes: [note] }, { printing: true });

    await vi.waitFor(() =>
      expect(page.getByTestId("glucose-plot").element().querySelector("svg")).not.toBeNull()
    );
    await expect.element(marks()).not.toBeInTheDocument();
  });
});

describe("the glucose chart while the thresholds are not known", () => {
  function unknownView(): ChartDataView {
    const serverChartData = chartData({
      systemEventMarkers: [{ id: "e", time: middle, eventType: SystemEventType.Info }],
    });
    let view!: ChartDataView;
    $effect.root(() => {
      view = createChartDataView({
        serverChartData,
        thresholdsOverride: null,
        glucoseData: serverChartData.glucoseData.map((p) => ({
          ...p,
          color: GLUCOSE_NEUTRAL_COLOR,
        })),
        predictionData: null,
        predictionError: null,
        chartDataError: null,
        predictionAvailability: "unavailable",
        effectiveShowPredictions: false,
        nowMinute: start + HOUR,
        lookbackHours: 1,
        fullDataRange: range,
        displayDateRange: range,
        displayDateRangeWithPredictions: range,
        fullXDomain: range,
      });
    });
    return view;
  }

  it.each([
    ["continuous", "deviation", 0],
    ["threshold", "deviation", 0],
    ["single", "deviation", 0],
    ["threshold", "full", 1],
  ] as const)(
    "names no range in the plot, the legend or the tooltip, with a %s line and a %s area",
    async (lineColorMode, areaMode, gradients) => {
      const { container } = await render(GlucoseChartView, {
        ...shared(),
        view: unknownView(),
        appearance: { lineColorMode, pointColorMode: lineColorMode, areaMode },
      });

      const tooltip = await tooltipAtMiddle();

      expect(tooltip.innerHTML).toContain(GLUCOSE_NEUTRAL_COLOR);
      expect(tooltip.innerHTML).not.toContain("--glucose-");
      expect(container.innerHTML).not.toMatch(/glucose-(very-)?(low|high|in-range)|oklch\(/);
      expect(container.querySelectorAll("linearGradient")).toHaveLength(gradients);
      expect(container.textContent).not.toMatch(/in range|range limits|target/i);

      const plot = page.getByTestId("glucose-plot").element().getBoundingClientRect();
      const event = container.querySelector(".lucide-info")!.getBoundingClientRect();
      expect(event.top).toBeGreaterThan(plot.top + plot.height / 4);
      expect(event.bottom).toBeLessThan(plot.bottom - shared().padding.bottom);
    }
  );
});

describe("the glucose chart's forecast", () => {
  it("is called a forecast under the pointer, and a click on it inspects no reading", async () => {
    const serverChartData = chartData({
      glucoseData: [{ time: start, sgv: 100, direction: "Flat" }],
    });
    let view!: ChartDataView;
    $effect.root(() => {
      view = createChartDataView({
        serverChartData,
        glucoseData: serverChartData.glucoseData,
        predictionData: {
          timestamp: new Date(start),
          currentBg: 100,
          delta: null,
          eventualBg: 140,
          iob: null,
          cob: null,
          sensitivityRatio: null,
          intervalMinutes: 5,
          curves: {
            main: [30, 45, 60].map((m) => ({ timestamp: start + m * MINUTE, value: 140 })),
            iobOnly: [],
            uam: [],
            cob: [],
            zeroTemp: [],
          },
        },
        predictionError: null,
        chartDataError: null,
        predictionAvailability: "available",
        effectiveShowPredictions: true,
        nowMinute: start,
        lookbackHours: 1,
        fullDataRange: range,
        displayDateRange: range,
        displayDateRangeWithPredictions: range,
        fullXDomain: range,
      });
    });
    const inspection = { inspect: vi.fn(), inspectFromTrack: vi.fn() };
    await render(GlucoseChartView, {
      ...shared(),
      view,
      inspection,
      predictions: { show: true, enabled: true, displayMode: "main" },
    });
    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
    const box = plot.element().getBoundingClientRect();
    const hover = (fraction: number) =>
      userEvent.hover(plot, { position: { x: box.width * fraction, y: box.height / 2 } });
    const text = () => document.querySelector(".lc-tooltip-root")?.textContent;
    const clickPoint = () =>
      userEvent.click(plot.element().querySelector<SVGCircleElement>(".lc-highlight-point")!);

    await vi.waitFor(async () => {
      await hover(0.75);
      expect(text()).toMatch(/Forecast.*140 mg\/dL/);
    });
    expect(text()).not.toContain("Glucose");
    await clickPoint();
    expect(inspection.inspect).not.toHaveBeenCalled();

    await vi.waitFor(async () => {
      await hover(0.02);
      expect(text()).toMatch(/Glucose.*100 mg\/dL/);
    });
    await clickPoint();
    expect(inspection.inspect).toHaveBeenCalledWith(
      new Date(start),
      expect.objectContaining({ sgv: 100, direction: "Flat" }),
      undefined
    );
  });
});

describe("the chart tooltip in a basal gap", () => {
  const gapAt = (from: number) =>
    chartData({
      maxBasalRate: 2,
      basalSeries: [
        { timestamp: start, rate: 1.23, origin: "Inferred" },
        { timestamp: from, origin: "Unknown" },
        { timestamp: start + 50 * MINUTE, rate: 2, origin: "Algorithm" },
      ],
    });

  it("says that there is no basal schedule, and gives no rate", async () => {
    await render(GlucoseChart, { ...shared(), xDomain: range, data: gapAt(start + 20 * MINUTE) });

    const text = (await tooltipAtMiddle()).textContent!;
    expect(text).toContain("No basal schedule");
    expect(text).not.toContain("1.23");
  });

  it("gives the rate outside the gap", async () => {
    await render(GlucoseChart, { ...shared(), xDomain: range, data: gapAt(start + 45 * MINUTE) });

    const text = (await tooltipAtMiddle()).textContent!;
    expect(text).toContain("1.23");
    expect(text).not.toContain("No basal schedule");
  });
});

describe("the time label under the plot", () => {
  const label = () =>
    [...document.querySelectorAll<HTMLElement>(".lc-tooltip-root")].find((tooltip) =>
      /^\s*\d+:\d\d [AP]M\s*$/.test(tooltip.textContent)
    );
  /** Draws the chart and puts the pointer at the middle of its plot. */
  const hovered = async (timeHref?: (time: Date | undefined) => string) => {
    let view!: ChartDataView;
    $effect.root(() => {
      view = createChartDataView({
        serverChartData: chartData(),
        glucoseData: chartData().glucoseData,
        predictionData: null,
        predictionError: null,
        chartDataError: null,
        predictionAvailability: "unavailable",
        effectiveShowPredictions: false,
        nowMinute: start,
        lookbackHours: 1,
        fullDataRange: range,
        displayDateRange: range,
        displayDateRangeWithPredictions: range,
        fullXDomain: range,
      });
    });
    await render(GlucoseChartView, { ...shared(), view, timeHref });
    const plot = page.getByTestId("glucose-plot");
    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
    const box = plot.element().getBoundingClientRect();
    await vi.waitFor(async () => {
      await userEvent.hover(plot, { position: { x: box.width / 2, y: box.height / 2 } });
      expect(label()).toBeDefined();
    });
    return { plot, box };
  };

  it("is a link the pointer reaches from the plot, one pixel at a time", async () => {
    const { plot, box } = await hovered((time) => `#${time?.getTime()}`);
    const link = label()!.querySelector("a")!;
    expect(link.getAttribute("href")).toBe(`#${middle}`);

    const edge = Math.floor(box.height - shared().padding.bottom);
    for (let y = edge - 3; y <= edge + 8; y++) {
      await userEvent.hover(plot, { position: { x: box.width / 2, y } });
      await new Promise((settled) => setTimeout(settled, 20));
    }
    // Longer than the fade of a tooltip that closes.
    await new Promise((settled) => setTimeout(settled, 300));

    expect(document.elementFromPoint(box.x + box.width / 2, box.y + edge + 8)).toBe(link);
  });

  it("is plain text without an address, and lets the pointer through", async () => {
    await hovered();

    expect(label()!.querySelector("a")).toBeNull();
    expect(getComputedStyle(label()!).pointerEvents).toBe("none");
  });
});
