import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";

type Status = { available: boolean; source: string | null; missingSetting: string | null };

const forecast = vi.hoisted(() => ({
  status: { available: true, source: "OrefWasm", missingSetting: null } as Status,
}));

vi.mock("#lib/api/chart-data.remote.js", () => ({
  getChartData: vi.fn(async () =>
    (await import("@nocturne/charts/core")).transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
    })
  ),
}));
vi.mock("#lib/api/predictions.remote.js", async () => {
  const { remoteQueryError } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getPredictions: vi.fn(() =>
      forecast.status.missingSetting
        ? remoteQuery(() => null)
        : remoteQueryError(new Error("Loop is down"))
    ),
    getPredictionStatus: vi.fn(() => remoteQuery(() => forecast.status)),
  };
});
vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { servedChartOptions } = await import("#lib/test-fixtures/served-chart-options.js");
  return { getChartOptions: () => remoteQuery(() => servedChartOptions) };
});

import Harness from "./DeferredPlotHarness.test.svelte";

const FAILED = "Predictions are unavailable right now.";

function draw(showPredictions: boolean) {
  vi.spyOn(console, "error").mockImplementation(() => {});
  render(Harness, { props: { initiallyDeferred: false, showPredictions, onready: () => {} } });
  return page.getByTestId("glucose-plot");
}

describe("GlucoseChartCard when the forecast read fails", () => {
  afterEach(() => {
    forecast.status = { available: true, source: "OrefWasm", missingSetting: null };
  });

  it("shows the error in the plot when the chart's options ask for a forecast", async () => {
    const plot = draw(true);

    await expect.element(plot.getByText(FAILED)).toBeVisible();
  });

  it("shows none when the options turn the forecast off", async () => {
    const plot = draw(false);

    await vi.waitFor(() => expect(plot.element().querySelector("svg")).not.toBeNull());
    await new Promise((resolve) => setTimeout(resolve, 200));
    expect(plot.element().textContent).not.toContain(FAILED);
  });

  it("shows only the notice when a setting is missing, which the server answers with no forecast", async () => {
    forecast.status = { available: true, source: "OrefWasm", missingSetting: "sensitivity" };
    const plot = draw(true);

    await expect
      .element(page.getByTestId("forecast-off"))
      .toHaveTextContent("Forecast off: no insulin sensitivity set.");
    await new Promise((resolve) => setTimeout(resolve, 200));
    expect(plot.element().textContent).not.toContain(FAILED);
  });
});
