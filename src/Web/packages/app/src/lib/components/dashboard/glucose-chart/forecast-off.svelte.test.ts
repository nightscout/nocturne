import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { page as pageState } from "$app/state";

type Status = { available: boolean; source: string | null; missingSetting: string | null };

const predictionStatus = vi.hoisted(() => ({
  value: { available: false, source: null, missingSetting: null } as Status,
}));

const SET_HERE = { name: "Default", source: "Entered" };
const profile = vi.hoisted(() => ({ inUse: undefined as object | undefined }));

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", () => ({
  getActivationStatus: () => remoteQuery(() => ({ profileInUse: profile.inUse })),
}));
vi.mock("#lib/api/chart-data.remote.js", async () => {
  const { emptyChartDataQuery } = await import("#lib/test-stubs/empty-chart-data.js");
  return { getChartData: vi.fn(() => emptyChartDataQuery()) };
});
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() => remoteQuery(() => predictionStatus.value)),
}));

vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { servedChartOptions } = await import("#lib/test-fixtures/served-chart-options.js");
  return { getChartOptions: () => remoteQuery(() => servedChartOptions) };
});

import Harness from "./DeferredPlotHarness.test.svelte";

const controls = () => page.getByTestId("prediction-controls");

describe("GlucoseChartCard with no forecast", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["*"] };
    profile.inUse = SET_HERE;
  });
  afterEach(() => {
    pageState.data = {};
    predictionStatus.value = { available: false, source: null, missingSetting: null };
  });

  it("names the setting to a reader who cannot set it, with no instruction or link", async () => {
    pageState.data = { effectivePermissions: ["glucose.read", "therapy.read"] };
    predictionStatus.value = { available: true, source: "OrefWasm", missingSetting: "sensitivity" };
    await render(Harness, {
      props: { initiallyDeferred: false, showPredictions: true, onready: () => {} },
    });

    const note = controls().getByTestId("forecast-off");
    await expect.element(note).toMatchTextContent(/^Forecast off: no insulin sensitivity set\.$/);
    expect(note.getByRole("link").elements()).toHaveLength(0);
  });

  it("says which setting turns the forecast off, with a link to where it is set", async () => {
    predictionStatus.value = { available: true, source: "OrefWasm", missingSetting: "sensitivity" };
    await render(Harness, {
      props: { initiallyDeferred: false, showPredictions: true, onready: () => {} },
    });

    const note = controls().getByTestId("forecast-off");
    await expect.element(note).toMatchTextContent("Forecast off: no insulin sensitivity set.");
    await expect
      .element(
        note.getByRole("link", { name: "Set the insulin sensitivity in the therapy profile." })
      )
      .toHaveAttribute("href", expect.stringMatching(/\/settings\/profile\?name=Default$/));
  });

  it("says that the app that manages the profile did not send the setting, with a link to view it", async () => {
    profile.inUse = { name: "Default", source: "Synced", sourceName: "MyLife" };
    predictionStatus.value = { available: true, source: "OrefWasm", missingSetting: "sensitivity" };
    await render(Harness, {
      props: { initiallyDeferred: false, showPredictions: true, onready: () => {} },
    });

    const note = controls().getByTestId("forecast-off");
    await expect
      .element(note)
      .toMatchTextContent(
        "Forecast off: no insulin sensitivity set. MyLife manages this profile and did not send an insulin sensitivity. Set the value in MyLife, or copy the profile to set it in Nocturne."
      );
    await expect
      .element(note.getByRole("link"))
      .toMatchTextContent(/^Set the value in MyLife, or copy the profile to set it in Nocturne\.$/);
  });

  it("only links to the profile while it is not known who manages it", async () => {
    profile.inUse = undefined;
    predictionStatus.value = { available: true, source: "OrefWasm", missingSetting: "sensitivity" };
    await render(Harness, {
      props: { initiallyDeferred: false, showPredictions: true, onready: () => {} },
    });

    const note = controls().getByTestId("forecast-off");
    await expect
      .element(note)
      .toMatchTextContent(
        /^Forecast off: no insulin sensitivity set\.\s+View the therapy profile\.$/
      );
    await expect
      .element(note.getByRole("link", { name: "View the therapy profile." }))
      .toHaveAttribute("href", expect.stringMatching(/\/settings\/profile$/));
  });

  it("names the insulin action time and links to Devices when that is missing", async () => {
    predictionStatus.value = {
      available: true,
      source: "OrefWasm",
      missingSetting: "insulin_action_time",
    };
    await render(Harness, {
      props: { initiallyDeferred: false, showPredictions: true, onready: () => {} },
    });

    const note = controls().getByTestId("forecast-off");
    await expect.element(note).toMatchTextContent("Forecast off: no insulin action time set.");
    await expect
      .element(note.getByRole("link"))
      .toHaveAttribute("href", expect.stringMatching(/\/setup\/devices$/));
  });

  it("keeps the forecast controls when the card draws a forecast it was given", async () => {
    predictionStatus.value = { available: true, source: "OrefWasm", missingSetting: "sensitivity" };
    const at = Date.now();
    await render(Harness, {
      props: {
        initiallyDeferred: false,
        showPredictions: true,
        externalPredictionData: {
          timestamp: new Date(at),
          currentBg: 120,
          delta: 0,
          eventualBg: 110,
          iob: 1,
          cob: 0,
          sensitivityRatio: 1,
          intervalMinutes: 5,
          curves: {
            main: [{ timestamp: at + 5 * 60 * 1000, value: 115 }],
            iobOnly: [],
            uam: [],
            cob: [],
            zeroTemp: [],
          },
        },
        onready: () => {},
      },
    });

    await vi.waitFor(() => expect(controls().element().childElementCount).toBeGreaterThan(0));
    expect(page.getByTestId("forecast-off").elements()).toHaveLength(0);
  });

  it("shows no note when prediction is not set up", async () => {
    predictionStatus.value = { available: false, source: "None", missingSetting: null };
    await render(Harness, {
      props: { initiallyDeferred: false, showPredictions: true, onready: () => {} },
    });

    await expect.element(page.getByTestId("glucose-plot")).toBeInTheDocument();
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(page.getByTestId("forecast-off").elements()).toHaveLength(0);
  });

  it("shows the forecast controls, not the note, when no setting is missing", async () => {
    predictionStatus.value = { available: true, source: "OrefWasm", missingSetting: null };
    await render(Harness, {
      props: { initiallyDeferred: false, showPredictions: true, onready: () => {} },
    });

    await vi.waitFor(() => expect(controls().element().childElementCount).toBeGreaterThan(0));
    expect(page.getByTestId("forecast-off").elements()).toHaveLength(0);
  });
});
