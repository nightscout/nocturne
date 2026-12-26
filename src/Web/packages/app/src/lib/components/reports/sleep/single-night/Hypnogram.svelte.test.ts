import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { paddedAxisMax } from "@nocturne/charts/core";
import { SensorRangeSide, SleepStageType } from "#lib/api/index.js";

const start = new Date("2026-09-01T00:00:00Z");
const end = new Date("2026-09-01T06:00:00Z");

let basal: unknown;
let actogram: unknown = { glucoseData: [], glucoseMax: null, thresholds: {} };

vi.mock("#lib/api/actogram.remote.js", () => ({
  getActogramData: () => remoteQuery(() => actogram),
}));

vi.mock("#lib/api/generated/chartDatas.generated.remote.js", () => ({
  getBasalSeries: () => remoteQuery(() => basal),
}));

import Hypnogram from "./Hypnogram.svelte";

const basalOf = (maxBasalRate: number) => ({
  maxBasalRate,
  points: [
    {
      timestamp: start.getTime(),
      rate: 1,
      scheduledRate: 1,
      origin: "Scheduled",
      fillColor: "insulin-basal",
    },
  ],
});

async function deliveredHeight(maxBasalRate: number): Promise<number> {
  basal = basalOf(maxBasalRate);
  const { container } = await render(Hypnogram, {
    stages: [],
    startTime: start,
    endTime: end,
  });
  await expect.element(page.getByText("Basal", { exact: true })).toBeVisible();
  const rect = container.querySelector('rect[opacity="0.6"]');
  return Number(rect?.getAttribute("height"));
}

describe("Hypnogram basal lane", () => {
  beforeEach(() => {
    basal = undefined;
  });

  it.each([2, 4])(
    "draws the delivered rate against the server's maximum, %s U/h, with headroom over it",
    async (maxBasalRate) => {
      const laneDepth = 24;

      expect(await deliveredHeight(maxBasalRate)).toBeCloseTo(
        laneDepth / paddedAxisMax(0, maxBasalRate)!
      );
    }
  );

  it("hatches a basal gap to the next rate and draws no delivery there", async () => {
    const HOUR = 3_600_000;
    const point = (hours: number, rate?: number) => ({
      timestamp: start.getTime() + hours * HOUR,
      rate,
      origin: rate === undefined ? "Unknown" : "Scheduled",
      fillColor: "insulin-basal",
    });
    basal = { maxBasalRate: 1, points: [point(0, 1), point(2), point(4, 1)] };
    const { container } = await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect.poll(() => container.querySelectorAll("[data-testid='basal-gap']").length).toBe(1);
    const box = (r: Element) => [Number(r.getAttribute("x")), Number(r.getAttribute("width"))];
    const [gapX, gapWidth] = box(container.querySelector("[data-testid='basal-gap']")!);
    const [before, after] = [...container.querySelectorAll('rect[opacity="0.6"]')].map(box);
    expect(before[0] + before[1]).toBeCloseTo(gapX);
    expect(gapX + gapWidth).toBeCloseTo(after[0]);
  });

  it.each([
    [
      "alone",
      {
        rate: 3,
        extendedBolusRate: 2,
        origin: "ExtendedBolus",
        fillColor: "insulin-extended-bolus",
      },
    ],
    [
      "that a bolus counts",
      {
        rate: 1,
        origin: "Scheduled",
        fillColor: "insulin-basal",
        drawn: {
          rate: 3,
          extendedBolusRate: 2,
          origin: "ExtendedBolus",
          fillColor: "insulin-extended-bolus",
          countedByBolus: { treatmentId: "b", time: start.getTime(), insulin: 5 },
        },
      },
    ],
  ])("stacks an extended bolus %s on the scheduled basal under it", async (_, delivery) => {
    basal = {
      maxBasalRate: 3,
      points: [
        {
          timestamp: start.getTime(),
          ...delivery,
          scheduledRate: 1,
        },
      ],
    };
    const { container } = await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect.poll(() => container.querySelectorAll('rect[opacity="0.9"]').length).toBe(2);
    const rects = [...container.querySelectorAll('rect[opacity="0.9"]')];
    expect(rects.map((r) => r.getAttribute("fill"))).toEqual([
      "var(--insulin-basal)",
      "var(--insulin-extended-bolus)",
    ]);
    const [below, bolus] = rects.map((r) => ({
      y: Number(r.getAttribute("y")),
      height: Number(r.getAttribute("height")),
    }));
    expect(bolus.y + bolus.height).toBeCloseTo(below.y);
    expect(bolus.height).toBeCloseTo(2 * below.height);

    await userEvent.hover(rects[1], { force: true });
    await expect.element(page.getByText("Extended bolus")).toBeVisible();
    const said = page.getByText(
      /The bolus of 5\.00U at .+ includes the insulin above the scheduled basal/
    );
    if ("drawn" in delivery) await expect.element(said).toBeVisible();
    else await expect.element(said).not.toBeInTheDocument();
  });

  it("cuts a rate above the axis at the top of the lane", async () => {
    basal = basalOf(1);
    (basal as ReturnType<typeof basalOf>).points[0].rate = 1080;
    const { container } = await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect.poll(() => container.querySelector('rect[opacity="0.6"]')).not.toBeNull();
    const height = container.querySelector('rect[opacity="0.6"]')!.getAttribute("height");
    // The lane is 28 px high, with 2 px left free at each edge
    expect(Number(height)).toBe(24);
  });

  it("hatches the whole night for a series with no known rate", async () => {
    basal = { maxBasalRate: 0, points: [{ timestamp: start.getTime(), origin: "Unknown" }] };
    const { container } = await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect.element(page.getByText("Basal", { exact: true })).toBeVisible();
    expect(container.querySelectorAll("[data-testid='basal-gap']")).toHaveLength(1);
  });

  it("draws no basal lane for a series with no point", async () => {
    basal = { maxBasalRate: 0, points: [] };
    await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await new Promise((resolve) => setTimeout(resolve, 200));
    await expect.element(page.getByText("Basal", { exact: true })).not.toBeInTheDocument();
  });

  it("holds the last rate to now in a night that is not over", async () => {
    vi.useFakeTimers({ now: start.getTime() + 3 * 3_600_000, toFake: ["Date"] });
    try {
      const [now] = basalOf(1).points;
      const later = { ...now, timestamp: end.getTime() - 3_600_000 };
      basal = { maxBasalRate: 1, points: [now, later] };
      const { container } = await render(Hypnogram, { stages: [], startTime: start, endTime: end });

      await expect.element(page.getByText("Basal", { exact: true })).toBeVisible();
      expect(container.querySelectorAll('rect[opacity="0.6"]')).toHaveLength(1);
      const rate = container.querySelector('rect[opacity="0.6"]');
      const width = (r: Element | null) => Number(r?.getAttribute("width"));
      // The lane is the 6 hour night with half an hour at each side.
      const lanes = [...container.querySelectorAll("rect.opacity-15")];
      expect(width(rate) / width(lanes[0])).toBeCloseTo(3 / 7);
    } finally {
      vi.useRealTimers();
    }
  });

  it("draws no basal lane for the empty range a reader without treatments.read is sent", async () => {
    basal = basalOf(0);
    await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await new Promise((resolve) => setTimeout(resolve, 200));
    await expect.element(page.getByText("Basal", { exact: true })).not.toBeInTheDocument();
  });

  it("draws no basal lane before the server has answered", async () => {
    basal = undefined;
    await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect.element(page.getByText("Basal", { exact: true })).not.toBeInTheDocument();
  });
});

describe("Hypnogram glucose overlay", () => {
  beforeEach(() => {
    basal = undefined;
  });

  it("draws against the maximum the server sends, with headroom over it", async () => {
    actogram = {
      glucoseData: [
        { mills: start.getTime() + 3_600_000, sgv: 100, color: "var(--glucose-in-range)" },
        { mills: start.getTime() + 7_200_000, sgv: 300, color: "var(--glucose-high)" },
      ],
      glucoseMax: 300,
      thresholds: {},
    };
    const { container } = await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect.poll(() => container.querySelectorAll("circle").length).toBe(2);
    const [low, high] = [...container.querySelectorAll("circle")].map((c) =>
      Number(c.getAttribute("cy"))
    );

    expect(high / low).toBeCloseTo((315 - 300) / (315 - 100));
  });

  it.each([
    [SensorRangeSide.Above, "HIGH"],
    [undefined, "300 mg/dL"],
  ])("a reading with the side %s reads %s in the tooltip", async (outsideSensorRange, text) => {
    actogram = {
      glucoseData: [
        {
          mills: (start.getTime() + end.getTime()) / 2,
          sgv: 300,
          color: "red",
          outsideSensorRange,
        },
      ],
      glucoseMax: 300,
      thresholds: {},
    };
    const { container } = await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await expect.poll(() => container.querySelectorAll("circle").length).toBe(1);
    await userEvent.hover(container.querySelector("circle")!, { force: true });

    await expect
      .poll(() =>
        page
          .getByText("Glucose", { exact: true })
          .elements()
          .map((label) => label.parentElement?.textContent?.replace(/\s+/g, " ").trim())
      )
      .toContain(`Glucose ${text}`);
  });

  it("draws no overlay for a night with no readings", async () => {
    actogram = { glucoseData: [], glucoseMax: null, thresholds: {} };
    const { container } = await render(Hypnogram, { stages: [], startTime: start, endTime: end });

    await new Promise((resolve) => setTimeout(resolve, 200));
    expect(container.querySelectorAll("circle")).toHaveLength(0);
  });
});

describe("Hypnogram stage spans", () => {
  beforeEach(() => {
    basal = undefined;
  });

  it("marks each span with its display lane, not the stage's text", async () => {
    const { container } = await render(Hypnogram, {
      stages: [
        {
          stage: SleepStageType.AwakeInBed,
          startTime: start.toISOString(),
          endTime: "2026-09-01T01:00:00Z",
        },
        {
          stage: SleepStageType.Deep,
          startTime: "2026-09-01T01:00:00Z",
          endTime: end.toISOString(),
        },
      ],
      startTime: start,
      endTime: end,
    });

    await expect.element(page.getByText("Sleep stages through the night")).toBeInTheDocument();
    const lanes = [...container.querySelectorAll("rect[data-lane]")].map((rect) =>
      rect.getAttribute("data-lane")
    );
    expect(lanes).toEqual(["awake", "deep"]);
  });
});
