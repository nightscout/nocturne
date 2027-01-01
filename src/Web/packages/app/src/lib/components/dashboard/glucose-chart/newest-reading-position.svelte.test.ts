import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const readChart = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: readChart }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() =>
    remoteQuery(() => ({ available: true, source: "OrefWasm", missingSetting: null }))
  ),
}));
vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { servedChartOptions } = await import("#lib/test-fixtures/served-chart-options.js");
  return { getChartOptions: () => remoteQuery(() => servedChartOptions) };
});

import {
  colorTheme,
  glucoseChartLookback,
  glucoseUnits,
  predictionMinutes,
} from "#lib/stores/appearance-store.svelte.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { emptyChartDataQuery } from "#lib/test-stubs/empty-chart-data.js";
import type { NewestReadingPosition } from "./engine/newest-reading-position.svelte";
import Harness from "./NewestReadingHarness.test.svelte";

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;

/** Readings five minutes apart that rise by one, the newest `age` minutes old. */
const readingsTo = (age: number, hours = 6, now = Date.now()) =>
  Array.from({ length: hours * 12 }, (_, i) => ({
    time: now - age * MINUTE - (hours * 12 - 1 - i) * 5 * MINUTE,
    sgv: 100 + (i % 40),
  }));

const box = () => page.getByTestId("card-box").element();
const cardElement = () => box().firstElementChild!;
const plot = () => page.getByTestId("glucose-plot").element();

/** The centre of the point the chart draws furthest right, in pixels of the card. */
function drawnNewest() {
  const card = cardElement().getBoundingClientRect();
  const centres = [...plot().querySelectorAll("svg circle.opacity-90")].map((circle) => {
    const { left, top, width, height } = circle.getBoundingClientRect();
    return { x: left + width / 2 - card.left, y: top + height / 2 - card.top };
  });
  return centres.reduce((a, b) => (b.x > a.x ? b : a));
}

const drawnPoints = () => plot().querySelectorAll("svg circle.opacity-90").length;

/** After the next frame is laid out and painted. */
const painted = () =>
  new Promise<void>((resolve) =>
    requestAnimationFrame(() => {
      const { port1, port2 } = new MessageChannel();
      port1.onmessage = () => resolve();
      port2.postMessage(null);
    })
  );
async function settled() {
  for (let i = 0; i < 6; i++) await painted();
}

type Report = NewestReadingPosition | null;

function onTheCurve(position: Report | undefined) {
  expect(position).toBeTruthy();
  const at = drawnNewest();
  expect(Math.abs(position!.x - at.x), `x ${position!.x} against ${at.x}`).toBeLessThan(0.5);
  expect(Math.abs(position!.y - at.y), `y ${position!.y} against ${at.y}`).toBeLessThan(0.5);
}

describe.each([390, 1280])("the newest reading's position, %ipx wide", (width) => {
  beforeEach(async () => {
    await page.viewport(width, 1100);
    readChart.mockImplementation(() => emptyChartDataQuery());
    glucoseChartLookback.current = 6;
  });
  afterEach(() => {
    colorTheme.current = "nocturne";
    glucoseUnits.current = "mg/dl";
    glucoseChartLookback.current = 6;
    predictionMinutes.current = 30;
  });

  async function mount(props: Partial<Parameters<typeof render<typeof Harness>>[1]> = {}) {
    const reports: Report[] = [];
    let store!: RealtimeStore;
    const { rerender, unmount } = await render(Harness, {
      readings: readingsTo(3),
      onreport: (position: Report) => reports.push(position),
      onstore: (made: RealtimeStore) => {
        // The store outlives a test.
        made.entries = [];
        made.now = Date.now();
        store = made;
      },
      ...props,
    });
    return { reports, store, rerender, unmount, last: () => reports.at(-1) };
  }

  async function drawn(props?: Parameters<typeof mount>[0]) {
    const chart = await mount(props);
    await vi.waitFor(() => onTheCurve(chart.last()));
    await settled();
    onTheCurve(chart.last());
    return chart;
  }

  it("is the reading's own time and value on the curve, not Now", async () => {
    const readings = readingsTo(40);
    const { last } = await drawn({ readings });

    expect(last()).toMatchObject({
      time: new Date(readings.at(-1)!.time),
      mgdl: readings.at(-1)!.sgv,
    });
    // Forty of the 360 minutes shown lie between the reading and the plot's right edge.
    const { right, width: plotWidth } = plot().getBoundingClientRect();
    const fromRight = right - cardElement().getBoundingClientRect().left - last()!.x;
    expect(fromRight).toBeGreaterThan((plotWidth * 40) / 360);
  });

  it.each([
    ["LOW", "Below", 39],
    ["HIGH", "Above", 401],
  ])("is at the stand-in value of a %s", async (_, outsideSensorRange, sgv) => {
    const readings = readingsTo(3);
    readings[readings.length - 1] = { ...readings.at(-1)!, sgv, outsideSensorRange } as never;
    const { last } = await drawn({ readings });
    expect(last()!.mgdl).toBe(sgv);
  });

  it("is reported once for a chart that stands still, also when the card grows below the plot", async () => {
    const { reports } = await drawn();
    const before = reports.length;
    expect(before).toBe(1);

    const card = cardElement() as HTMLElement;
    const measured = vi.spyOn(plot(), "getBoundingClientRect");
    card.style.height = `${card.offsetHeight + 40}px`;
    await vi.waitFor(() => expect(measured).toHaveBeenCalled());
    glucoseUnits.current = "mmol";
    await settled();
    expect(reports.slice(before)).toEqual([]);
    onTheCurve(reports.at(-1));
  });

  it("tells a listener that comes back, or a new one, where the reading is", async () => {
    const { rerender, reports, last } = await drawn();
    const at = last();
    await rerender({ silent: true });
    await rerender({ silent: false });
    await vi.waitFor(() => expect(reports).toEqual([at, null, at]));

    const other = vi.fn();
    await rerender({ onreport: other });
    await vi.waitFor(() => expect(other.mock.calls).toEqual([[at]]));
  });

  it("does not leave a withdrawn listener with a reading that has gone", async () => {
    glucoseChartLookback.current = 1;
    const { rerender, store, last } = await drawn();
    await rerender({ silent: true });
    store.now += 2 * HOUR;
    await settled();
    await rerender({ silent: false });
    await settled();
    expect(last()).toBeNull();
  });

  it("stays on the last reading in view while the server has one of the running minute", async () => {
    const minute = Math.floor(Date.now() / MINUTE) * MINUTE;
    const readings = [...readingsTo(3, 6, minute), { time: minute + 20_000, sgv: 180 }];
    const { last, store } = await mount({ readings });
    store.now = minute + 30_000;
    await vi.waitFor(() => expect(last()?.time.getTime()).toBe(readings.at(-2)!.time));

    store.now = minute + MINUTE;
    await vi.waitFor(() => expect(last()!.time.getTime()).toBe(minute + 20_000));
    await settled();
    onTheCurve(last());
  });

  it("follows each painted frame of a resize", async () => {
    const { rerender, last, reports } = await drawn();
    const before = reports.length;
    for (const share of [96, 90, 82, 75, 84, 100]) {
      await rerender({ boxWidth: `${share}%` });
      await painted();
      await painted();
      onTheCurve(last());
    }
    expect(reports.length).toBeGreaterThan(before);
    expect(reports.slice(before)).not.toContain(null);
  });

  it("follows a zoom that holds the reading, goes in one that does not, and comes back with a reset", async () => {
    // The strip starts at 48 hours, so its handles are apart.
    glucoseChartLookback.current = 24;
    const { last } = await drawn({ readings: readingsTo(3, 47) });
    const start = { ...last()! };
    const drag = async (side: "left" | "right", share: number) => {
      const strip = document.querySelector(".mini-overview-chart .lc-brush-container")!;
      const handle = document.querySelector(`.mini-overview-chart [data-position=${side}]`)!;
      const area = strip.getBoundingClientRect();
      const from = handle.getBoundingClientRect().left + 2;
      const to = area.left + area.width * share;
      const at = (type: string, target: EventTarget, clientX: number) =>
        target.dispatchEvent(
          new PointerEvent(type, {
            bubbles: true,
            button: 0,
            pointerId: 1,
            clientX,
            clientY: area.top + area.height / 2,
          })
        );
      at("pointerdown", handle, from);
      for (const step of [0.25, 0.5, 0.75, 1]) {
        at("pointermove", window, from + (to - from) * step);
        await painted();
      }
      at("pointerup", window, to);
    };

    await drag("left", 0.8);
    await expect.element(page.getByText("Zoomed view")).toBeVisible();
    await settled();
    onTheCurve(last());
    expect(last()!.y).not.toBe(start.y);

    await drag("right", 0.9);
    await vi.waitFor(() => expect(last()).toBeNull());

    await page.getByRole("button", { name: "Reset zoom" }).first().click();
    await vi.waitFor(() => onTheCurve(last()));
    await settled();
    onTheCurve(last());
  });

  it("moves to a new reading, also one that raises the axis", async () => {
    const { last, store } = await drawn();
    const old = last()!;
    const mills = Math.floor(store.now / MINUTE) * MINUTE;
    store.entries = [{ _id: "new", type: "sgv", mills, sgv: 390 }] as never;

    await vi.waitFor(() => expect(last()!.time.getTime()).toBe(mills));
    await settled();
    onTheCurve(last());
    expect(last()).toMatchObject({ mgdl: 390 });
    expect(last()!.x).toBeGreaterThan(old.x);
  });

  it("moves left as time passes with no reading, and goes when the reading leaves the window", async () => {
    glucoseChartLookback.current = 1;
    const { last, store } = await drawn();
    const old = last()!;
    store.now += 20 * MINUTE;
    await vi.waitFor(() => expect(last()!.x).toBeLessThan(old.x - 10));
    await settled();
    onTheCurve(last());

    store.now += HOUR;
    await vi.waitFor(() => expect(last()).toBeNull());
  });

  it("follows the length of the history and of the forecast", async () => {
    const now = Date.now();
    const externalPredictionData = {
      timestamp: new Date(now),
      curves: {
        main: [{ timestamp: now, value: 120 }],
        iobOnly: [],
        uam: [],
        cob: [],
        zeroTemp: [],
      },
    } as never;
    const { last } = await drawn({ card: { showPredictions: true, externalPredictionData } });

    for (const change of [
      () => (glucoseChartLookback.current = 3),
      () => (predictionMinutes.current = 240),
      () => (predictionMinutes.current = 60),
    ]) {
      const { x } = last()!;
      change();
      await vi.waitFor(() => expect(last()!.x).not.toBe(x));
      await settled();
      onTheCurve(last());
    }
  });

  it("follows the plot when only the header above it grows", async () => {
    const { last } = await drawn();
    const { x, y } = last()!;
    // Of a fixed height, so that no size but the header's changes.
    const card = cardElement() as HTMLElement;
    card.style.height = `${card.offsetHeight}px`;
    const header = card.querySelector<HTMLElement>("[data-slot=card-header]")!;
    header.style.height = `${header.offsetHeight + 40}px`;
    await vi.waitFor(() => expect(last()!.y).toBeCloseTo(y + 40, 1));
    await settled();
    onTheCurve(last());
    expect(last()!.x).toBe(x);
  });

  it("reports nothing with no reading", async () => {
    const { reports } = await mount({ readings: [] });
    await vi.waitFor(() => expect(plot().querySelector("svg")).not.toBeNull());
    await settled();
    expect(reports).toEqual([]);
  });

  it("reports nothing when the newest reading is older than the time shown", async () => {
    const { reports } = await mount({ readings: readingsTo(9 * 60, 12) });
    await vi.waitFor(() => expect(plot().querySelector("svg")).not.toBeNull());
    await settled();
    expect(reports).toEqual([]);
  });

  it("reports nothing on an earlier day, and the reading in a range that reaches now", async () => {
    const now = Date.now();
    const day = 24 * HOUR;
    const { reports, rerender, last } = await mount({
      readings: readingsTo(24 * 60, 6, now),
      card: { dateRange: { from: new Date(now - 2 * day), to: new Date(now - day + HOUR) } },
    });
    await vi.waitFor(() => expect(plot().querySelector("svg circle")).not.toBeNull());
    await settled();
    expect(reports).toEqual([]);

    await rerender({
      readings: readingsTo(3, 6, now),
      card: { dateRange: { from: new Date(now - 6 * HOUR), to: new Date(now + 2 * HOUR) } },
    });
    await vi.waitFor(() => onTheCurve(last()));
  });

  it("starts when the plot is drawn, goes while the card is hidden, and ends with the card", async () => {
    const { reports, rerender, unmount, last } = await mount({ card: { deferDrawing: true } });
    await settled();
    expect(reports).toEqual([]);

    const complete = vi.fn();
    const watch = new MutationObserver(() => reports.length === 0 && complete(drawnPoints()));
    watch.observe(plot(), { childList: true, subtree: true });
    await rerender({ card: { deferDrawing: false } });
    await vi.waitFor(() => onTheCurve(last()));
    watch.disconnect();
    // The curve came before the first report.
    expect(Math.max(...complete.mock.calls.map(([points]) => points))).toBeGreaterThan(0);
    await rerender({ hidden: true });
    await vi.waitFor(() => expect(last()).toBeNull());
    await rerender({ hidden: false });
    await vi.waitFor(() => onTheCurve(last()));
    await unmount();
    expect(last()).toBeNull();
  });

  it("keeps a deleted reading for as long as the chart draws it, and then moves to the one before", async () => {
    const readings = readingsTo(3);
    const { last, rerender, store } = await drawn({ readings });
    const deleted = readings.at(-1)!;
    store.glucoseRevision += 1;
    await settled();
    expect(last()!.time.getTime()).toBe(deleted.time);
    onTheCurve(last());

    await rerender({ readings: readings.slice(0, -1) });
    await vi.waitFor(() => expect(last()!.time.getTime()).toBe(readings.at(-2)!.time));
    await settled();
    onTheCurve(last());
  });

  it("is that of the first current reading that the chart draws, else the newest", async () => {
    const readings = readingsTo(3);
    const third = readings.at(-3)!;
    const { last, rerender } = await drawn({ readings });

    await rerender({ card: { currentReadings: [third.time + 90_000, third.time + 400] } });
    await vi.waitFor(() => expect(last()!.time.getTime()).toBe(third.time));
    expect(last()!.mgdl).toBe(third.sgv);

    await rerender({ card: { currentReadings: [third.time + 40_000] } });
    await vi.waitFor(() => onTheCurve(last()));
  });

  it("follows the plot of the Nightscout theme and back", async () => {
    const { last } = await drawn();
    const nocturne = last()!;
    colorTheme.current = "nightscout";
    const dots = () => [...plot().querySelectorAll("svg circle")];
    await vi.waitFor(() => {
      expect(document.querySelector("[data-testid=nightscout-chart] svg circle")).not.toBeNull();
      const card = cardElement().getBoundingClientRect();
      const near = dots().some((dot) => {
        const at = dot.getBoundingClientRect();
        return (
          Math.abs(at.left + at.width / 2 - card.left - last()!.x) < 0.5 &&
          Math.abs(at.top + at.height / 2 - card.top - last()!.y) < 0.5
        );
      });
      expect(near).toBe(true);
    });
    colorTheme.current = "nocturne";
    await vi.waitFor(() => expect(last()).toEqual(nocturne));
  });

  /** Every change to the plot's drawing between the mount and a chart at rest. */
  async function drawing(silent: boolean) {
    const changes: string[] = [];
    const observer = new MutationObserver((records) => {
      for (const { type, target, attributeName } of records)
        if ((target as Element).closest?.("[data-testid=glucose-plot]"))
          changes.push(`${type} ${target.nodeName} ${attributeName}`);
    });
    observer.observe(document.body, { subtree: true, childList: true, attributes: true });
    const { rerender, unmount } = await render(Harness, {
      readings: readingsTo(3),
      silent,
      onreport: () => {},
      onstore: (store: RealtimeStore) => (store.entries = []),
    });
    await vi.waitFor(() => expect(plot().querySelector("svg circle")).not.toBeNull());
    await settled();
    await rerender({ boxWidth: "80%" });
    await settled();
    observer.disconnect();
    await unmount();
    return changes.length;
  }

  it("draws the chart no more often with a listener than without one", async () => {
    await drawing(true);
    const without = await drawing(true);
    expect(without).toBeGreaterThan(0);
    expect(await drawing(false)).toBe(without);
  });
});
