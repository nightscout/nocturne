import {
  deferredQuery,
  remoteQuery,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect, vi } from "vitest";

type Status = { available: boolean };

const predictionStatus = vi.hoisted(() => ({ held: null as RemoteQueryStub<Status> | null }));

function holdStatus() {
  const { query, settle } = deferredQuery<Status>();
  predictionStatus.held = query;
  return settle;
}

vi.mock("#lib/api/chart-data.remote.js", async () => {
  const { emptyChartDataQuery } = await import("#lib/test-stubs/empty-chart-data.js");
  return { getChartData: vi.fn(() => emptyChartDataQuery()) };
});
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(
    () => predictionStatus.held ?? remoteQuery(() => ({ available: false }))
  ),
}));

vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { servedChartOptions } = await import("#lib/test-fixtures/served-chart-options.js");
  return { getChartOptions: () => remoteQuery(() => servedChartOptions) };
});

import { colorTheme } from "#lib/stores/appearance-store.svelte.js";
import Harness from "./DeferredPlotHarness.test.svelte";

const plotArea = () => page.getByTestId("glucose-plot").element();

describe("GlucoseChartCard deferred drawing", () => {
  it("leaves the plot undrawn while drawing is deferred, and draws it once that ends", async () => {
    let setDeferred!: (deferred: boolean) => void;
    await render(Harness, {
      props: { initiallyDeferred: true, onready: (set) => (setDeferred = set) },
    });

    await expect.element(page.getByTestId("glucose-plot")).toBeInTheDocument();
    // Long enough for a frame and a task, which is all a release would wait.
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(plotArea().childElementCount).toBe(0);

    setDeferred(false);

    await vi.waitFor(() => expect(plotArea().childElementCount).toBeGreaterThan(0));
  });

  // Marks of the glucose line and of the bolus, which are drawn in different steps.
  const glucoseMarks = () => plotArea().querySelectorAll("svg circle").length;
  const layers = () => ({
    snapshot: plotArea().querySelector("[data-testid=plot-snapshot]") !== null,
    shown: [...plotArea().querySelectorAll(".lc-root-container")].some((chart) =>
      chart.checkVisibility({ visibilityProperty: true })
    ),
    marks: plotArea().querySelectorAll("svg *").length,
  });

  it("draws the plot in several tasks, under the server's picture until the last", async () => {
    let setDeferred!: (deferred: boolean) => void;
    await render(Harness, {
      props: {
        initiallyDeferred: true,
        plotSnapshot: "<p>picture</p>",
        bolusMarkers: [{ time: Date.now() - 8 * 60 * 1000, insulin: 2 }],
        onready: (set) => (setDeferred = set),
      },
    });
    await expect.element(page.getByText("picture")).toBeVisible();

    const seen: ReturnType<typeof layers>[] = [];
    const observer = new MutationObserver(() => seen.push(layers()));
    observer.observe(plotArea(), { childList: true, subtree: true });
    setDeferred(false);
    await vi.waitFor(() => expect(layers()).toMatchObject({ snapshot: false, shown: true }));
    observer.disconnect();

    const covered = seen.filter((state) => state.snapshot);
    expect(covered.every((state) => !state.shown)).toBe(true);
    expect(new Set(covered.map((state) => state.marks)).size).toBeGreaterThan(2);
    expect(seen.every((state) => state.snapshot || state.shown)).toBe(true);
    expect(glucoseMarks()).toBeGreaterThan(0);
  });

  it("does not show the server's picture again over a plot mounted later", async () => {
    let setDeferred!: (deferred: boolean) => void;
    await render(Harness, {
      props: {
        initiallyDeferred: true,
        plotSnapshot: "<p>picture</p>",
        onready: (set) => (setDeferred = set),
      },
    });
    await expect.element(page.getByText("picture")).toBeVisible();
    setDeferred(false);
    await vi.waitFor(() => expect(layers()).toMatchObject({ snapshot: false, shown: true }));

    let pictures = 0;
    const observer = new MutationObserver(
      () => (pictures += document.querySelectorAll("[data-testid=plot-snapshot]").length)
    );
    observer.observe(document.body, { childList: true, subtree: true });
    const theme = colorTheme.current;
    try {
      const first = plotArea();
      colorTheme.current = "nightscout";
      await expect.element(page.getByTestId("nightscout-chart")).toBeInTheDocument();
      colorTheme.current = theme;
      await vi.waitFor(() => expect(layers().shown).toBe(true));
      expect(plotArea()).not.toBe(first);
      expect(page.getByTestId("nightscout-chart").query()).toBeNull();
    } finally {
      colorTheme.current = theme;
      observer.disconnect();
    }
    expect(pictures).toBe(0);
  });

  it("draws the plot straight away when nothing defers it", async () => {
    await render(Harness, { props: { initiallyDeferred: false, onready: () => {} } });

    await expect.element(page.getByTestId("glucose-plot")).toBeInTheDocument();
    expect(plotArea().childElementCount).toBeGreaterThan(0);
  });

  afterEach(() => {
    predictionStatus.held = null;
  });

  it.each([
    ["a desktop card", 1440, false],
    ["a phone, where the controls take their own line", 375, true],
  ])(
    "keeps the plot where it was reserved on %s when the plot and the prediction controls arrive",
    async (_name, width, narrow) => {
      await page.viewport(width, 900);
      const reportStatus = holdStatus();
      let setDeferred!: (deferred: boolean) => void;
      await render(Harness, {
        props: {
          initiallyDeferred: true,
          showPredictions: true,
          narrow,
          onready: (set) => (setDeferred = set),
        },
      });

      const title = page.getByText("Blood glucose");
      await expect.element(title).toBeVisible();
      const reservedTop = plotArea().getBoundingClientRect().top;
      expect(plotArea().childElementCount).toBe(0);

      reportStatus({ available: true });
      setDeferred(false);
      await vi.waitFor(() => expect(plotArea().childElementCount).toBeGreaterThan(0));
      await expect.element(page.getByText("Cone")).toBeVisible();

      expect(plotArea().getBoundingClientRect().top).toBe(reservedTop);
    }
  );

  describe("the prediction controls' line on a narrow card", () => {
    const controlsSlot = () => page.getByTestId("prediction-controls").element();

    async function renderNarrow() {
      const reportStatus = holdStatus();
      await render(Harness, {
        props: { initiallyDeferred: false, showPredictions: true, narrow: true, onready: () => {} },
      });
      return reportStatus;
    }

    it("is reserved while the prediction status is pending", async () => {
      await renderNarrow();

      await expect.element(page.getByText("Blood glucose")).toBeVisible();
      expect(controlsSlot().getBoundingClientRect().height).toBe(32);
    });

    it("collapses once the status says predictions are unavailable", async () => {
      const reportStatus = await renderNarrow();
      await expect.element(page.getByText("Blood glucose")).toBeVisible();

      reportStatus({ available: false });

      await vi.waitFor(() => expect(controlsSlot().getBoundingClientRect().height).toBe(0));
    });

    it("stays reserved once the status says predictions are available", async () => {
      const reportStatus = await renderNarrow();
      await expect.element(page.getByText("Blood glucose")).toBeVisible();

      reportStatus({ available: true });

      await expect.element(page.getByText("Cone")).toBeVisible();
      expect(controlsSlot().getBoundingClientRect().height).toBeGreaterThanOrEqual(32);
    });
  });
});
