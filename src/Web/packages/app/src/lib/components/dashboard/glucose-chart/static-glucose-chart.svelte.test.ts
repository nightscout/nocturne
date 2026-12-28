import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { GlucoseChart, transformChartData } from "@nocturne/charts";
import { PredictionDisplayMode } from "@nocturne/charts/core";
import { BasalDeliveryOrigin, ChartColor } from "#lib/api/index.js";
import { glucoseChartLabels } from "./chart-labels.svelte";

const start = Date.UTC(2026, 9, 29, 6);
const HOUR = 60 * 60 * 1000;

/**
 * The package's chart drawn from props alone: no realtime store, no remote function and no app
 * context, as a host outside the app would draw it.
 */
describe("@nocturne/charts GlucoseChart", () => {
  it("draws the plot and the legend from data and labels", async () => {
    const data = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      iobSeries: [
        { timestamp: start, value: 1 },
        { timestamp: start + HOUR, value: 1 },
      ],
      cobSeries: [
        { timestamp: start, value: 30 },
        { timestamp: start + HOUR, value: 30 },
      ],
      glucoseData: Array.from({ length: 36 }, (_, i) => ({
        time: start + i * 5 * 60 * 1000,
        sgv: 90 + i * 5,
      })),
      bolusMarkers: [{ time: start + HOUR, insulin: 2.5, treatmentId: "b1" }],
      carbMarkers: [{ time: start + 2 * HOUR, carbs: 40, treatmentId: "c1" }],
    });

    const { container } = await render(GlucoseChart, {
      data,
      xDomain: { from: new Date(start), to: new Date(start + 3 * HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      heightClass: "h-[400px] w-[600px]",
    });

    await expect.element(page.getByTestId("glucose-plot")).toBeVisible();
    await expect.element(page.getByText("In range")).toBeVisible();
    await expect.element(page.getByText("High", { exact: true })).toBeVisible();
    await expect.element(page.getByText("2.5U")).toBeInTheDocument();
    await expect.element(page.getByText("40g")).toBeInTheDocument();
    expect(container.querySelector("path.fill-iob-basal\\/60")).toBeNull();
    expect(container.querySelector("path.fill-carbs\\/40")).toBeNull();
  });

  it("leaves the legend out when showLegend is false", async () => {
    await render(GlucoseChart, {
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        glucoseData: [{ time: start, sgv: 120 }],
      }),
      xDomain: { from: new Date(start), to: new Date(start + HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      heightClass: "h-[400px] w-[600px]",
      showLegend: false,
    });

    await expect.element(page.getByTestId("glucose-plot")).toBeVisible();
    await expect.element(page.getByText("In range")).not.toBeInTheDocument();
  });

  it("reports where a reading draws, inside the plot's padding", async () => {
    let toPixel: ((time: Date, mgdl: number) => { x: number; y: number }) | undefined;
    await render(GlucoseChart, {
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        glucoseData: [{ time: start, sgv: 120 }],
      }),
      xDomain: { from: new Date(start), to: new Date(start + HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      heightClass: "h-[400px] w-[600px]",
      onGlucosePlot: (fn) => (toPixel = fn),
    });

    await expect.poll(() => toPixel).toBeDefined();
    // With no basal, IOB or mode lanes the glucose track fills the plot: 48px gutters, 8px top, 30px bottom.
    expect(toPixel!(new Date(start), 0)).toEqual({ x: 48, y: 370 });
    expect(toPixel!(new Date(start + HOUR), 0).x).toBe(552);
  });

  const glucoseData = Array.from({ length: 12 }, (_, i) => ({
    time: start + i * 5 * 60 * 1000,
    sgv: 100 + i * 5,
  }));

  async function drawn(overrides: Partial<Parameters<typeof transformChartData>[0]>, now?: number) {
    const data = transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData,
      ...overrides,
    });
    return render(GlucoseChart, {
      data,
      xDomain: { from: new Date(start), to: new Date(start + HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      now,
      heightClass: "h-[400px] w-[600px]",
    });
  }

  // The plot is 504 px wide for the hour, inside its gutters.
  it.each([
    ["to the window's end", undefined, 504],
    ["to now when that is earlier", start + HOUR / 2, 252],
  ])("draws the only basal rate of a window %s", async (_, now, width) => {
    const { container } = await drawn(
      {
        maxBasalRate: 1,
        basalSeries: [
          {
            timestamp: start,
            rate: 1,
            scheduledRate: 1,
            origin: BasalDeliveryOrigin.Inferred,
            fillColor: ChartColor.InsulinBasal,
          },
        ],
      },
      now
    );

    const delivered = () => [...container.querySelectorAll('rect[opacity="0.4"]')];
    await expect.poll(() => delivered().length).toBe(2);
    for (const rect of delivered())
      expect([rect.getAttribute("x"), rect.getAttribute("width")].map(Number)).toEqual([0, width]);

    const scheduled = container.querySelector<SVGPathElement>("path.stroke-muted-foreground\\/50");
    expect(scheduled?.getBBox().width).toBeCloseTo(width);
  });

  it("draws the last rate of an area to the window's end", async () => {
    const { container } = await drawn({
      maxBasalRate: 2,
      basalSeries: [
        { timestamp: start, rate: 1, origin: BasalDeliveryOrigin.Scheduled },
        { timestamp: start + HOUR / 2, rate: 2, origin: BasalDeliveryOrigin.Algorithm },
      ],
    });

    const areas = () => [
      ...container.querySelectorAll<SVGPathElement>("path.opacity-\\(--segment-opacity\\)"),
    ];
    await expect.poll(() => areas().some((area) => area.getBBox().x > 200)).toBe(true);
    expect(Math.max(...areas().map((a) => a.getBBox().x + a.getBBox().width))).toBeCloseTo(504);
  });

  const trackLabels = (container: HTMLElement) =>
    [...container.querySelectorAll("svg text")].map((t) => t.textContent?.trim());

  const glucoseTicks = (container: HTMLElement) =>
    trackLabels(container)
      .filter((label) => /^\d+$/.test(label ?? ""))
      .map(Number);
  const highestTick = (container: HTMLElement) => Math.max(...glucoseTicks(container));

  it("draws the plot and its axis for a window with no readings", async () => {
    const { container } = await drawn({
      glucoseData: [],
      carbMarkers: [{ time: start + HOUR / 2, carbs: 40, treatmentId: "c1" }],
    });

    await expect.element(page.getByText("40g")).toBeInTheDocument();
    await expect.poll(() => highestTick(container)).toBe(250);
  });

  it.each(["default", "nightscout"] as const)(
    "hatches a basal gap and draws no rate across it (%s)",
    async (variant) => {
      const MINUTE = 60 * 1000;
      const { container } = await render(GlucoseChart, {
        data: transformChartData({
          maxBasalRate: 2,
          maxIob: 0,
          minIob: 0,
          maxCob: 0,
          glucoseData,
          basalSeries: [
            { timestamp: start, rate: 1, origin: "Inferred" },
            { timestamp: start + 20 * MINUTE, origin: "Unknown" },
            { timestamp: start + 30 * MINUTE, rate: 2, origin: "Inferred" },
            { timestamp: start + 40 * MINUTE, origin: "Unknown" },
          ],
        }),
        xDomain: { from: new Date(start), to: new Date(start + HOUR) },
        glucoseUnits: "mg/dl",
        labels: glucoseChartLabels(),
        format: { locale: "en-US", hour12: true },
        padding: { left: 0, right: 0, top: 0, bottom: 0 },
        heightClass: "h-[400px] w-[600px]",
        variant,
      });

      const spans = (selector: string) =>
        [...container.querySelectorAll(selector)].map((r) => [
          Math.round(Number(r.getAttribute("x"))),
          Math.round(Number(r.getAttribute("width"))),
        ]);
      await expect
        .poll(() => spans("[data-testid='basal-gap']"))
        .toEqual([
          [200, 100],
          [400, 200],
        ]);
      expect(spans("rect[fill='var(--insulin-basal)']")).toEqual([
        [0, 200],
        [300, 100],
      ]);
    }
  );

  it("keys a basal gap in the legend only while the window has one", async () => {
    const point = { timestamp: start, rate: 1 };
    const gap = { timestamp: start + HOUR / 2, origin: "Unknown" as const };

    const { unmount } = await drawn({ maxBasalRate: 1, basalSeries: [point, gap] });
    await expect.element(page.getByText("No basal schedule")).toBeVisible();
    await unmount();

    await drawn({ maxBasalRate: 1, basalSeries: [point] });
    await expect.element(page.getByText("In range")).toBeVisible();
    await expect.element(page.getByText("No basal schedule")).not.toBeInTheDocument();
  });

  it("raises the axis for a brush over an older peak, and lowers it again", async () => {
    const at = (minutes: number) => new Date(start + minutes * 60 * 1000);
    const props = {
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        glucoseData: [
          { time: start - 4 * HOUR, sgv: 380 },
          { time: start - 4 * HOUR + 5 * 60 * 1000, sgv: 410 },
          ...glucoseData,
        ],
      }),
      xDomain: { from: at(0), to: at(60) },
      glucoseUnits: "mg/dl" as const,
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      heightClass: "h-[400px] w-[600px]",
    };
    const { container, rerender } = await render(GlucoseChart, props);
    await expect.poll(() => highestTick(container)).toBe(250);

    await rerender({ brushDomain: [at(-270), at(-210)] });
    await expect.poll(() => highestTick(container)).toBe(400);

    await rerender({ brushDomain: null });
    await expect.poll(() => highestTick(container)).toBe(250);
  });

  it("holds the forecast it draws, and not one it leaves out", async () => {
    const predictionData = {
      timestamp: new Date(start + HOUR / 2),
      currentBg: null,
      delta: null,
      eventualBg: null,
      iob: null,
      cob: null,
      sensitivityRatio: null,
      intervalMinutes: 5,
      curves: {
        main: [
          { timestamp: start + HOUR / 2, value: 150 },
          { timestamp: start + 0.9 * HOUR, value: 410 },
        ],
        iobOnly: [],
        uam: [],
        cob: [],
        zeroTemp: [],
      },
    };
    const props = {
      data: transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0, glucoseData }),
      xDomain: { from: new Date(start), to: new Date(start + HOUR) },
      glucoseUnits: "mg/dl" as const,
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      heightClass: "h-[400px] w-[600px]",
      predictionData,
      predictions: { show: true, enabled: true, displayMode: PredictionDisplayMode.Main },
    };
    const { container, rerender } = await render(GlucoseChart, props);
    const forecastLines = () => container.querySelectorAll("path.stroke-pred-main");
    await expect.poll(() => highestTick(container)).toBe(400);
    await expect.poll(forecastLines).toHaveLength(1);

    for (const off of [{ show: false }, { enabled: false }]) {
      await rerender({ predictions: { ...props.predictions, ...off } });
      await expect.poll(() => highestTick(container)).toBe(250);
      expect(forecastLines()).toHaveLength(0);

      await rerender({ predictions: props.predictions });
      await expect.poll(() => highestTick(container)).toBe(400);
      await expect.poll(forecastLines).toHaveLength(1);
    }
  });

  it("leaves out the part of a longer curve that the cone does not reach", async () => {
    const points = (...values: number[]) =>
      values.map((value, i) => ({ timestamp: start + HOUR / 2 + i * 5 * 60 * 1000, value }));
    const { container } = await render(GlucoseChart, {
      data: transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0, glucoseData }),
      xDomain: { from: new Date(start), to: new Date(start + HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      heightClass: "h-[400px] w-[600px]",
      predictionData: {
        timestamp: new Date(start + HOUR / 2),
        currentBg: null,
        delta: null,
        eventualBg: null,
        iob: null,
        cob: null,
        sensitivityRatio: null,
        intervalMinutes: 5,
        curves: {
          main: points(150, 150),
          iobOnly: [],
          uam: points(150, 320, 410),
          cob: [],
          zeroTemp: [],
        },
      },
      predictions: { show: true, enabled: true, displayMode: PredictionDisplayMode.Cone },
    });

    await expect.poll(() => highestTick(container)).toBe(300);
  });

  it("draws the glucose lane from the readings alone", async () => {
    const { container } = await drawn({});

    await expect
      .poll(() => container.querySelector('[data-testid="glucose-plot"] svg'))
      .not.toBeNull();
  });

  const lanes = {
    basalSeries: [{ timestamp: start, rate: 0.8 }],
    iobSeries: [{ timestamp: start, value: 0 }],
  };

  it("draws no basal or IOB lane for the empty ranges a reader without treatments.read is sent", async () => {
    const { container } = await drawn(lanes);

    await expect
      .poll(() => container.querySelector('[data-testid="glucose-plot"] svg'))
      .not.toBeNull();
    const labels = trackLabels(container);
    expect(labels).not.toContain(glucoseChartLabels().basal);
    expect(labels).not.toContain(glucoseChartLabels().iobCob);
  });

  it("draws the basal and IOB lanes for ranges the server sent", async () => {
    const { container } = await drawn({
      ...lanes,
      maxBasalRate: 1.5,
      maxIob: 2,
      minIob: 0,
    });

    await expect.poll(() => trackLabels(container)).toContain(glucoseChartLabels().basal);
    expect(trackLabels(container)).toContain(glucoseChartLabels().iobCob);
  });

  type Plot = (time: Date, mgdl: number) => { x: number; y: number };

  /** The chart with where it draws a glucose value, once it has drawn. */
  async function plotted(
    overrides: Partial<Parameters<typeof transformChartData>[0]>,
    props: object = {}
  ) {
    let toPixel: Plot | undefined;
    const { container } = await render(GlucoseChart, {
      data: transformChartData({
        maxBasalRate: 0,
        maxIob: 0,
        minIob: 0,
        maxCob: 0,
        glucoseData,
        ...overrides,
      }),
      xDomain: { from: new Date(start), to: new Date(start + HOUR) },
      glucoseUnits: "mg/dl",
      labels: glucoseChartLabels(),
      format: { locale: "en-US", hour12: true },
      padding: { left: 0, right: 0, top: 0, bottom: 0 },
      heightClass: "h-[400px] w-[600px]",
      onGlucosePlot: (fn: Plot) => (toPixel = fn),
      ...props,
    });
    await expect.poll(() => toPixel).toBeDefined();
    const top = page.getByTestId("glucose-plot").element().getBoundingClientRect().top;
    const heightsOf = (selector: string) =>
      [...container.querySelectorAll<SVGGraphicsElement>(selector)]
        .map((mark) => {
          const box = mark.getBoundingClientRect();
          return box.top + box.height / 2 - top;
        })
        .sort((a, b) => b - a);
    /** Checks that the marks lie at these glucose values, given from the lowest, and nowhere else. */
    const expectAt = async (selector: string, ...values: number[]) => {
      await expect.poll(() => heightsOf(selector)).toHaveLength(values.length);
      for (const [i, mgdl] of values.entries())
        await expect
          .poll(() => heightsOf(selector)[i])
          .toBeCloseTo(toPixel!(new Date(start), mgdl).y, 0);
    };
    return { container, expectAt };
  }

  // The basal lane hangs from the top of the plot, so a higher rate reaches further down.
  it("draws a temp basal at the delivered rate, over the schedule's line", async () => {
    const point = { rate: 2, scheduledRate: 0.8, origin: BasalDeliveryOrigin.Algorithm };
    const { container } = await plotted({
      maxBasalRate: 3,
      basalSeries: [
        { ...point, timestamp: start },
        { ...point, timestamp: start + HOUR },
      ],
    });

    const boxOf = (selector: string) => {
      const mark = container.querySelector<SVGGraphicsElement>(selector);
      expect(mark).not.toBeNull();
      return mark!.getBBox();
    };
    await expect
      .poll(() => {
        const delivered = boxOf("path[fill='var(--insulin-basal)']");
        const schedule = boxOf("path.stroke-muted-foreground\\/50");
        return (schedule.y - delivered.y) / delivered.height;
      })
      .toBeCloseTo(0.4, 2);
  });

  it("draws no basal where the rate is not known", async () => {
    const at = (minutes: number) => start + minutes * 60 * 1000;
    const { container } = await plotted({
      maxBasalRate: 2,
      basalSeries: [
        { timestamp: at(0), rate: 1, origin: BasalDeliveryOrigin.Scheduled },
        { timestamp: at(20), origin: BasalDeliveryOrigin.Unknown },
        { timestamp: at(30), rate: 1, origin: BasalDeliveryOrigin.Scheduled },
        { timestamp: at(60), rate: 1, origin: BasalDeliveryOrigin.Scheduled },
      ],
    });

    await expect
      .poll(() =>
        [...container.querySelectorAll<SVGGraphicsElement>("path[fill='var(--insulin-basal)']")]
          .map((area) => area.getBBox())
          .map((box) => [Math.round(box.x), Math.round(box.width)])
      )
      .toEqual([
        [0, 200],
        [300, 300],
      ]);
  });

  it("writes a basal injection's units beside it", async () => {
    await plotted({
      basalInjectionMarkers: [{ id: "b1", time: start + HOUR / 2, units: 18 }],
    });

    await expect.element(page.getByText("18.0U", { exact: true })).toBeInTheDocument();
  });

  it.each([
    [48, "var(--glucose-very-low)"],
    [100, "var(--glucose-in-range)"],
    [300, "var(--glucose-very-high)"],
  ])("draws a finger stick of %s in the color of its own range", async (glucose, color) => {
    const { container } = await plotted({
      bgCheckMarkers: [{ time: start + HOUR / 2, glucose }],
    });

    await expect
      .poll(() => container.querySelector('polygon[points="0,-7 7,0 0,7 -7,0"]'))
      .not.toBeNull();
    expect(
      container.querySelector('polygon[points="0,-7 7,0 0,7 -7,0"]')!.getAttribute("fill")
    ).toBe(color);
  });

  it("draws the low and high limits and both ends of the personal target at their values", async () => {
    const { expectAt } = await plotted({
      thresholds: {
        veryLow: 54,
        low: 70,
        high: 180,
        veryHigh: 250,
        targetLow: 100,
        targetHigh: 120,
      },
    });

    await expectAt(".stroke-glucose-low\\/50", 70);
    await expectAt(".stroke-glucose-high\\/50", 180);
    await expectAt(".stroke-glucose-in-range\\/70", 100, 120);
  });

  it.each([
    [PredictionDisplayMode.Main, 150],
    [PredictionDisplayMode.Iob, 110],
    [PredictionDisplayMode.Zt, 90],
    [PredictionDisplayMode.Uam, 200],
    [PredictionDisplayMode.Cob, 230],
  ])("draws only the forecast curve chosen: %s", async (displayMode, value) => {
    const flat = (at: number) =>
      [0.5, 0.7, 0.9].map((share) => ({ timestamp: start + share * HOUR, value: at }));
    const { expectAt } = await plotted(
      {},
      {
        predictionData: {
          timestamp: new Date(start + HOUR / 2),
          currentBg: null,
          delta: null,
          eventualBg: null,
          iob: null,
          cob: null,
          sensitivityRatio: null,
          intervalMinutes: 5,
          curves: {
            main: flat(150),
            iobOnly: flat(110),
            zeroTemp: flat(90),
            uam: flat(200),
            cob: flat(230),
          },
        },
        predictions: { show: true, enabled: true, displayMode },
      }
    );

    await expectAt("path[class*='stroke-pred-']", value);
  });
});
