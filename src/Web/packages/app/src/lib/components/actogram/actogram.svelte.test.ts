import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { describe, expect, it, onTestFinished, vi } from "vitest";
import { createRawSnippet, flushSync } from "svelte";
import { SensorRangeSide } from "#lib/api/index.js";
import Actogram from "./Actogram.svelte";
import type { ActogramDay } from "./actogram";
import Harness from "./ActogramHarness.test.svelte";
import { servedDay, servedDays } from "#lib/test-stubs/actogram-days.js";

describe.each(["steps", "heart-rate"] as const)("%s actogram", (metric) => {
  it.each([
    { targetLow: 70, targetHigh: 180 },
    { targetLow: 100, targetHigh: 100 },
    { targetLow: 0, targetHigh: 0 },
  ])("renders readings with target bounds $targetLow / $targetHigh", async (targets) => {
    await render(Harness, { metric, ...targets });
    const readings = page.getByTestId(metric === "steps" ? "step-reading" : "heart-rate-reading");
    const glucose = page.getByTestId("actogram-glucose-reading");
    const limits = page.getByTestId("actogram-target-limit");

    await expect.element(readings.nth(1)).toBeInTheDocument();
    await expect.element(glucose.nth(1)).toBeInTheDocument();
    await expect.element(limits.nth(1)).toBeInTheDocument();
    expect(readings.elements()).toHaveLength(2);
    expect(glucose.elements()).toHaveLength(2);
    expect(limits.elements()).toHaveLength(2);
    for (const [index, value] of [targets.targetLow, targets.targetHigh].entries()) {
      await expect
        .poll(() => Number(limits.nth(index).element().getAttribute("y1")))
        .toBeCloseTo(64 * (1 - value / (250 * 1.05)));
    }
  });
});

describe("an actogram whose profile has no target", () => {
  it("draws no target limit and no target key", async () => {
    await render(Harness, { metric: "steps", targetLow: null, targetHigh: null });

    await expect.element(page.getByTestId("actogram-glucose-reading").nth(1)).toBeInTheDocument();
    expect(page.getByTestId("actogram-target-limit").elements()).toHaveLength(0);
    await expect.element(page.getByText(/Glucose target range/)).not.toBeInTheDocument();
  });
});

describe("an actogram with readings missing", () => {
  it("breaks the line, and keeps dots on paper only for the runs too short for a line", async () => {
    const day = servedDay("2026-10-06");
    const at = (hour: number, startsRun = false) => ({
      mills: day.startMills + hour * 3_600_000,
      sgv: 90 + hour,
      color: "red",
      startsRun,
    });
    const { container } = await render(Actogram, {
      props: {
        data: [],
        bgData: [at(1), at(2), at(10, true), at(11), at(20, true), at(30, true), at(30 + 1 / 60)],
        days: [day],
        thresholds: { low: 70, high: 180, veryLow: 54, veryHigh: 250 } as never,
        glucoseMax: 120,
        row: createRawSnippet(() => ({ render: () => "<g></g>" })),
      },
    });

    await expect
      .poll(() => container.querySelector("path.lc-spline-path, path.fill-none")?.getAttribute("d"))
      .toMatch(/M.*M/);
    expect(page.getByTestId("actogram-glucose-reading").elements()).toHaveLength(7);
    expect(page.getByTestId("actogram-lone-reading").elements()).toHaveLength(3);
  });
});

describe("the tooltip of a glucose reading", () => {
  it.each([
    [SensorRangeSide.Below, "LOW"],
    [undefined, "39 mg/dL"],
  ])("with the side %s says %s", async (outsideSensorRange, text) => {
    const day = servedDay("2026-10-06");
    await render(Actogram, {
      props: {
        data: [],
        bgData: [{ mills: day.startMills + 86_400_000, sgv: 39, color: "red", outsideSensorRange }],
        days: [day],
        thresholds: { low: 70, high: 180, veryLow: 54, veryHigh: 250 } as never,
        glucoseMax: 120,
        row: createRawSnippet(() => ({ render: () => "<g></g>" })),
      },
    });

    await userEvent.hover(page.getByTestId("actogram-glucose-reading").first(), { force: true });

    await expect
      .poll(() =>
        page
          .getByText("Glucose", { exact: true })
          .elements()
          .map((label) => label.parentElement?.textContent?.replace(/\s+/g, " ").trim())
      )
      .toContain(`Glucose ${text}`);
  });
});

describe("keyboard navigation", () => {
  const days = servedDays("2026-09-01", 40);
  const row = createRawSnippet(() => ({ render: () => "<g></g>" }));

  async function press(keys: string) {
    const onVisibleRangeChange = vi.fn();
    await render(Actogram, {
      props: { data: [], days, visibleCount: 5, onVisibleRangeChange, row },
    });
    await page.getByRole("toolbar").click();
    await userEvent.keyboard(keys);
    return onVisibleRangeChange;
  }

  it("moves one row per arrow key", async () => {
    const onVisibleRangeChange = await press("{ArrowDown}{ArrowDown}{ArrowUp}");

    await expect.poll(() => onVisibleRangeChange.mock.calls.length).toBe(3);
    expect(onVisibleRangeChange.mock.calls.at(-1)![0]).toEqual(days[1]);
  });

  it("moves a week with Shift", async () => {
    const onVisibleRangeChange = await press("{Shift>}{ArrowDown}{/Shift}");

    await expect.poll(() => onVisibleRangeChange.mock.calls.length).toBe(1);
    expect(onVisibleRangeChange.mock.calls[0][0]).toEqual(days[7]);
  });

  it("moves a month with Alt", async () => {
    const onVisibleRangeChange = await press("{Alt>}{ArrowDown}{/Alt}");

    await expect.poll(() => onVisibleRangeChange.mock.calls.length).toBe(1);
    expect(onVisibleRangeChange.mock.calls[0][0]).toEqual(days[30]);
  });
});

describe("the rows", () => {
  const row = createRawSnippet(() => ({ render: () => "<g></g>" }));
  const boundaries = () => page.getByTestId("actogram-dim-boundary").elements().length;

  it("are drawn a few a frame, in place from the start", async () => {
    vi.useFakeTimers({ toFake: ["requestAnimationFrame", "cancelAnimationFrame", "setTimeout"] });
    onTestFinished(() => void vi.useRealTimers());
    await render(Actogram, { props: { data: [], days: servedDays("2026-09-01", 7), row } });
    flushSync();

    expect(page.getByTestId("actogram-row").elements()).toHaveLength(7);
    expect(boundaries()).toBe(2);

    vi.advanceTimersToNextFrame();
    vi.advanceTimersByTime(1);
    flushSync();
    expect(boundaries()).toBe(4);

    await vi.runAllTimersAsync();
    expect(boundaries()).toBe(7);
  });

  it("are all in a print that starts before they are drawn", async () => {
    vi.useFakeTimers({ toFake: ["requestAnimationFrame", "cancelAnimationFrame", "setTimeout"] });
    onTestFinished(() => void vi.useRealTimers());
    await render(Actogram, { props: { data: [], days: servedDays("2026-09-01", 7), row } });
    flushSync();

    window.dispatchEvent(new Event("beforeprint"));
    flushSync();

    expect(boundaries()).toBe(7);
    window.dispatchEvent(new Event("afterprint"));
  });
});

describe("week buttons", () => {
  const newestFirst = servedDays("2026-08-02", 40).reverse();
  const row = createRawSnippet(() => ({ render: () => "<g></g>" }));

  it("Older week shows older days and Newer week returns", async () => {
    const onVisibleRangeChange = vi.fn();
    await render(Actogram, {
      props: { data: [], days: newestFirst, visibleCount: 5, onVisibleRangeChange, row },
    });
    const firstVisible = () => onVisibleRangeChange.mock.calls.at(-1)![0] as ActogramDay;

    await expect.element(page.getByRole("button", { name: "Newer week" })).toBeDisabled();
    await page.getByRole("button", { name: "Older week" }).click();
    await expect.poll(() => onVisibleRangeChange.mock.calls.length).toBe(1);
    expect(firstVisible().startMills).toBeLessThan(newestFirst[0].startMills);
    expect(firstVisible()).toEqual(newestFirst[7]);

    await page.getByRole("button", { name: "Newer week" }).click();
    await expect.poll(() => onVisibleRangeChange.mock.calls.length).toBe(2);
    expect(firstVisible()).toEqual(newestFirst[0]);
  });
});

describe("hour marks on DST rows", () => {
  const row = createRawSnippet(() => ({ render: () => "<g></g>" }));
  const centreX = (element: Element) => {
    const box = element.getBoundingClientRect();
    return box.left + box.width / 2;
  };

  async function renderRow(hours: number, nextHours = 24) {
    await render(Actogram, {
      props: { data: [], days: [servedDay("2026-03-08", 0, hours, nextHours)], row },
    });
    await expect.element(page.getByTestId("actogram-dim-boundary")).toBeInTheDocument();
  }

  async function expectMarksInsideTheRow() {
    const marks = page.getByTestId("actogram-hour-mark");
    await expect.element(marks.nth(7)).toBeInTheDocument();
    expect(marks.elements()).toHaveLength(8);
    const boundary = page.getByTestId("actogram-dim-boundary").element().getBoundingClientRect();
    const chart = page
      .getByTestId("actogram-row")
      .element()
      .querySelector("svg")!
      .getBoundingClientRect();
    for (const mark of marks.elements()) {
      const box = mark.getBoundingClientRect();
      expect(box.left).toBeGreaterThanOrEqual(chart.left - 0.5);
      expect(box.right).toBeLessThanOrEqual(chart.right + 0.5);
    }
    return { marks, boundary };
  }

  it.each([
    { name: "DST start", hours: 23 },
    { name: "DST end", hours: 25 },
  ])("puts the second midnight label on the dim boundary at $name", async ({ hours }) => {
    await renderRow(hours);
    const { marks, boundary } = await expectMarksInsideTheRow();

    const midnight = marks.nth(4).element();
    expect(midnight.textContent?.trim()).toBe("0h");
    expect(centreX(midnight)).toBeCloseTo(boundary.left, 0);
  });

  it.each([
    { name: "DST start", nextHours: 23 },
    { name: "DST end", nextHours: 25 },
  ])("keeps every label inside the row of the day before $name", async ({ nextHours }) => {
    await renderRow(24, nextHours);
    const { marks, boundary } = await expectMarksInsideTheRow();

    expect(centreX(marks.nth(4).element())).toBeCloseTo(boundary.left, 0);
  });

  it("draws no row labels on a 24 hour day", async () => {
    await renderRow(24);

    expect(page.getByTestId("actogram-hour-mark").elements()).toHaveLength(0);
  });
});

describe("an actogram's summary", () => {
  it("tells a screen reader how many days it draws, and what a row holds", async () => {
    await render(Harness, { metric: "steps", targetLow: 70, targetHigh: 180 });

    const summary = page.getByTestId("chart-summary").first();
    await expect.element(summary).toHaveClass("sr-only");
    await expect.element(summary).toMatchTextContent(/one row for each of 1 day\. .*48 hours/);
    await expect
      .element(page.getByTestId("chart-summary").nth(1))
      .toMatchTextContent(/: 2 marks and 2 glucose readings\./);
  });
});
