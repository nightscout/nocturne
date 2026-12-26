import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { AlertReplayEventKind, AlertRuleSeverity } from "@nocturne/api-client";
import { transformChartData } from "@nocturne/charts/core";
import { deferredQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: vi.fn() }));

import { getChartData } from "#lib/api/chart-data.remote.js";
import Harness from "./FiringChartHarness.test.svelte";

const HOUR = 60 * 60 * 1000;
const condition = { type: "glucose" } as never;

const answer = () =>
  transformChartData({
    maxBasalRate: 0,
    maxIob: 0,
    minIob: 0,
    maxCob: 0,
    glucoseData: [{ time: Date.now() - HOUR, sgv: 120 }],
  });

function props(at: Date) {
  return { at, kind: AlertReplayEventKind.Fired, severity: AlertRuleSeverity.Warning, condition };
}

const skeleton = () =>
  document.querySelector('[data-testid="alert-firing-chart"] [data-slot="skeleton"]');

describe("FiringChart", () => {
  it("shows the chart's error with no skeleton over it when the read fails", async () => {
    vi.mocked(getChartData).mockReturnValue(remoteQueryError(new Error("offline")) as never);
    vi.spyOn(console, "error").mockImplementation(() => {});

    await render(Harness, props(new Date(Date.now() - 6 * HOUR)));

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("The chart data could not be loaded.");
    expect(skeleton()).toBeNull();
  });

  it("marks the alert three hours into the five it shows", async () => {
    const read = deferredQuery<ReturnType<typeof answer>>();
    vi.mocked(getChartData).mockReturnValue(read.query as never);
    await render(Harness, props(new Date(Date.now() - 6 * HOUR)));
    read.settle(answer());

    const chart = page.getByTestId("alert-firing-chart");
    const center = (selector: string) => {
      const box = chart.element().querySelector(selector)?.getBoundingClientRect();
      return box ? box.left + box.width / 2 : NaN;
    };
    await expect.poll(() => center('circle[r="4"]')).toBeGreaterThan(0);
    const dot = center('circle[r="4"]');
    expect(dot).toBeCloseTo(center(String.raw`line.stroke-foreground\/80`), 0);
    const plot = chart.element().querySelector("svg")!.getBoundingClientRect();
    const [left, right] = [plot.left + 40, plot.right - 12];
    expect((dot - left) / (right - left)).toBeCloseTo(0.6, 1);
  });

  it("keeps the skeleton until the read for a new time settles", async () => {
    const first = deferredQuery<ReturnType<typeof answer>>();
    vi.mocked(getChartData).mockReturnValue(first.query as never);

    const screen = await render(Harness, props(new Date(Date.now() - 6 * HOUR)));
    await vi.waitFor(() => expect(skeleton()).not.toBeNull());

    first.settle(answer());
    await vi.waitFor(() => expect(skeleton()).toBeNull());

    const next = deferredQuery<ReturnType<typeof answer>>();
    vi.mocked(getChartData).mockReturnValue(next.query as never);
    await screen.rerender(props(new Date(Date.now() - 5 * HOUR)));

    await vi.waitFor(() => expect(skeleton()).not.toBeNull());
    next.settle(answer());
    await vi.waitFor(() => expect(skeleton()).toBeNull());
  });

  it("shows the skeleton when the selected time goes back to one that already drew, while its new read is pending", async () => {
    const a = new Date(Date.now() - 6 * HOUR);
    const b = new Date(Date.now() - 5 * HOUR);
    const first = deferredQuery<ReturnType<typeof answer>>();
    vi.mocked(getChartData).mockReturnValue(first.query as never);
    const screen = await render(Harness, props(a));
    first.settle(answer());
    await vi.waitFor(() => expect(skeleton()).toBeNull());

    vi.mocked(getChartData).mockReturnValue(deferredQuery().query as never);
    await screen.rerender(props(b));
    vi.mocked(getChartData).mockReturnValue(deferredQuery().query as never);
    await screen.rerender(props(a));

    await vi.waitFor(() => expect(skeleton()).not.toBeNull());
  });

  it.each([
    ["to its end", 1, 1, 1],
    ["to the edge of the chart when it ends later", 4, 2, 0],
    ["to the edge of the chart when no end is known", undefined, 2, 0],
  ])("draws the alert %s", async (_where, endedAfterHours, drawnHours, ends) => {
    const read = deferredQuery<ReturnType<typeof answer>>();
    vi.mocked(getChartData).mockReturnValue(read.query as never);
    const at = new Date(Date.now() - 6 * HOUR);
    await render(Harness, {
      ...props(at),
      endedAt:
        endedAfterHours === undefined ? undefined : new Date(at.getTime() + endedAfterHours * HOUR),
    });
    read.settle(answer());

    const chart = page.getByTestId("alert-firing-chart");
    const span = () => chart.element().querySelector('[data-testid="alert-span"]');
    await expect.poll(span).not.toBeNull();
    const plot = chart.element().querySelector("svg")!.getBoundingClientRect().width - 40 - 12;
    await expect
      .poll(() => span()!.getBoundingClientRect().width / plot)
      .toBeCloseTo(drawnHours / 5, 1);
    expect(chart.element().querySelectorAll('circle[fill="none"]')).toHaveLength(ends);
  });
});
