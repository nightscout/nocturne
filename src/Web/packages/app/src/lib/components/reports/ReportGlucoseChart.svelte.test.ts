import { deferredQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";

const { getChartData } = vi.hoisted(() => ({
  getChartData: vi.fn((_window: { startTime: number; endTime: number }) =>
    remoteQuery(() => transformed())
  ),
}));

vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData }));
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => ({ available: false }))),
}));

import { transformChartData } from "@nocturne/charts/core";
import Harness from "./ReportGlucoseChartHarness.test.svelte";

function transformed(withheldCategories: string[] = []) {
  return transformChartData({
    withheldCategories,
    maxBasalRate: 1,
    minIob: 0,
    maxIob: 2,
    maxCob: 20,
    thresholds: { low: 70, high: 180, veryLow: 54, veryHigh: 250 },
  });
}

const from = new Date(Date.UTC(2026, 9, 19));
const to = new Date(Date.UTC(2026, 9, 20));

let consoleError: ReturnType<typeof vi.spyOn> | undefined;

afterEach(() => {
  consoleError?.mockRestore();
  consoleError = undefined;
});

describe("ReportGlucoseChart", () => {
  it("reads the window it is given and draws the hosts' marks behind and over the trace", async () => {
    getChartData.mockClear();

    await render(Harness, { props: { from, to, insulin: true } });

    await vi.waitFor(() =>
      expect(getChartData.mock.calls.at(-1)?.[0].startTime).toBe(from.getTime())
    );
    await expect.element(page.getByTestId("under")).toBeInTheDocument();
    await expect.element(page.getByTestId("over")).toBeInTheDocument();
    await expect.element(page.getByText("Basal", { exact: true })).toBeInTheDocument();
    await expect.element(page.getByText("IOB/COB", { exact: true })).toBeInTheDocument();
  });

  it("leaves out the insulin tracks when asked for glucose only", async () => {
    await render(Harness, { props: { from, to, insulin: false } });

    await expect.element(page.getByTestId("over")).toBeInTheDocument();
    await expect.element(page.getByText("Basal", { exact: true })).not.toBeInTheDocument();
    await expect.element(page.getByText("IOB/COB", { exact: true })).not.toBeInTheDocument();
  });

  it.each([
    { insulin: true, names: "Blood glucose, Treatments" },
    { insulin: false, names: "Blood glucose" },
  ])(
    "names the rows it draws that the access leaves out (insulin: $insulin)",
    async ({ insulin, names }) => {
      getChartData.mockImplementation(() =>
        remoteQuery(() => transformed(["glucose.read", "treatments.read", "devices.read"]))
      );
      try {
        await render(Harness, { props: { from, to, insulin } });

        await expect
          .element(page.getByText(`Not available with your access: ${names}`, { exact: true }))
          .toBeVisible();
      } finally {
        getChartData.mockImplementation(() => remoteQuery(() => transformed()));
      }
    }
  );

  const glucoseTicks = (container: HTMLElement) =>
    [...container.querySelectorAll(".lc-axis-tick-label")]
      .map((tick) => tick.textContent?.trim() ?? "")
      .filter((tick) => /^\d+$/.test(tick))
      .map(Number);

  it("stays blank until the data arrives, then has its axis with no readings", async () => {
    const held = deferredQuery<ReturnType<typeof transformed>>();
    getChartData.mockClear();
    getChartData.mockReturnValueOnce(held.query);
    const { container } = await render(Harness, { props: { from, to, insulin: false } });
    await vi.waitFor(() => expect(getChartData).toHaveBeenCalled());

    expect(page.getByTestId("over").elements()).toHaveLength(0);
    expect(container.querySelector(".lc-axis-tick-label")).toBeNull();

    held.settle(transformed());

    await expect.element(page.getByTestId("over")).toBeInTheDocument();
    await expect.poll(() => Math.max(...glucoseTicks(container))).toBe(250);
  });

  it("shows a load error in the plot", async () => {
    getChartData.mockReturnValueOnce(remoteQueryError(new Error("offline")));
    await render(Harness, { props: { from, to, insulin: false } });

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("The chart data could not be loaded.");
    await expect.element(page.getByTestId("over")).toBeInTheDocument();
  });

  it("makes a new chart for a new window without an error while the first read is pending", async () => {
    consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
    const held = deferredQuery<ReturnType<typeof transformed>>();
    getChartData.mockClear();
    getChartData.mockReturnValueOnce(held.query);
    const { rerender } = await render(Harness, { props: { from, to, insulin: false } });
    await vi.waitFor(() => expect(getChartData).toHaveBeenCalledTimes(1));
    const next = new Date(to.getTime() + 24 * 60 * 60 * 1000);

    await rerender({ from: to, to: next, insulin: false });
    held.settle(transformed());

    await vi.waitFor(() =>
      expect(getChartData.mock.calls.at(-1)?.[0].startTime).toBe(to.getTime())
    );
    await expect.element(page.getByTestId("over")).toBeInTheDocument();
    expect(consoleError).not.toHaveBeenCalled();
  });

  it("makes a new chart for a new window without an error once the first has drawn", async () => {
    consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
    getChartData.mockClear();
    const { rerender } = await render(Harness, { props: { from, to, insulin: false } });
    await expect.element(page.getByTestId("over")).toBeInTheDocument();
    const next = new Date(to.getTime() + 24 * 60 * 60 * 1000);

    await rerender({ from: to, to: next, insulin: false });

    await vi.waitFor(() =>
      expect(getChartData.mock.calls.at(-1)?.[0].startTime).toBe(to.getTime())
    );
    await expect.element(page.getByTestId("over")).toBeInTheDocument();
    expect(consoleError).not.toHaveBeenCalled();
  });

  it("reports the read finished with data, once", async () => {
    const onSettled = vi.fn();
    await render(Harness, { props: { from, to, insulin: false, onSettled } });

    await vi.waitFor(() => expect(onSettled).toHaveBeenCalledTimes(1));
  });

  it("reports the read finished when it fails", async () => {
    consoleError = vi.spyOn(console, "error").mockImplementation(() => {});
    getChartData.mockReturnValueOnce(remoteQueryError(new Error("offline")));
    const onSettled = vi.fn();
    await render(Harness, { props: { from, to, insulin: false, onSettled } });

    await vi.waitFor(() => expect(onSettled).toHaveBeenCalledTimes(1));
  });
});
