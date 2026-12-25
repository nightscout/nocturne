import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/chart-data.remote.js", async () => {
  const { emptyChartDataQuery } = await import("#lib/test-stubs/empty-chart-data.js");
  return { getChartData: vi.fn(() => emptyChartDataQuery()) };
});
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

import { predictionDisplayMode, predictionEnabled } from "#lib/stores/appearance-store.svelte.js";
import Harness from "./DeferredPlotHarness.test.svelte";

const MINUTE = 60_000;

function recordedForecast() {
  const at = Date.now();
  const point = (minutes: number, value: number) => ({
    timestamp: at + minutes * MINUTE,
    value,
  });
  return {
    timestamp: new Date(at),
    currentBg: 120,
    delta: 0,
    eventualBg: 110,
    iob: 1,
    cob: 0,
    sensitivityRatio: 1,
    intervalMinutes: 5,
    curves: {
      main: [point(5, 118), point(10, 115), point(15, 112)],
      iobOnly: [],
      uam: [],
      cob: [],
      zeroTemp: [],
    },
  };
}

async function draw(showPredictions: boolean) {
  const { container } = await render(Harness, {
    props: {
      initiallyDeferred: false,
      showPredictions,
      externalPredictionData: recordedForecast(),
      onready: () => {},
    },
  });
  return {
    plotLines: () =>
      container.querySelectorAll('[data-testid="glucose-plot"] path.stroke-pred-main').length,
    stripLines: () =>
      container.querySelectorAll(".mini-overview-chart path.stroke-primary\\/60").length,
    stripDrawn: () => container.querySelector(".mini-overview-chart svg") !== null,
    plotDrawn: () => container.querySelector('[data-testid="glucose-plot"] path.stroke-2') !== null,
  };
}

describe("GlucoseChartCard forecast", () => {
  afterEach(() => {
    predictionEnabled.current = true;
    predictionDisplayMode.current = "cone";
  });

  it("is drawn by the plot and the overview strip when forecasts are on and there is data", async () => {
    predictionDisplayMode.current = "lines";
    const drawn = await draw(true);

    await expect.poll(drawn.plotLines).toBeGreaterThan(0);
    await expect.poll(drawn.stripLines).toBeGreaterThan(0);
  });

  it("is drawn by neither when forecasts are off", async () => {
    predictionDisplayMode.current = "lines";
    const drawn = await draw(false);

    await expect.poll(drawn.stripDrawn).toBe(true);
    await expect.poll(drawn.plotDrawn).toBe(true);
    expect(drawn.plotLines()).toBe(0);
    expect(drawn.stripLines()).toBe(0);
  });

  it("is drawn by neither when the forecast service is off, whatever is recorded", async () => {
    predictionDisplayMode.current = "lines";
    predictionEnabled.current = false;
    const drawn = await draw(true);

    await expect.poll(drawn.stripDrawn).toBe(true);
    await expect.poll(drawn.plotDrawn).toBe(true);
    expect(drawn.plotLines()).toBe(0);
    expect(drawn.stripLines()).toBe(0);
  });
});
