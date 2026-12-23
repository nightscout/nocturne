import { render } from "vitest-browser-svelte";
import { describe, it, expect, vi } from "vitest";
import Harness from "./ChartTextLabelHarness.test.svelte";
import GlucoseResponseChart from "#lib/components/dashboard/glucose-chart/dialogs/GlucoseResponseChart.svelte";
import type { PredictionData } from "#lib/api/predictions.remote.js";
import { predictionsUnavailable } from "#lib/api/predictions-messages.svelte.js";

/**
 * layerchart's <Text> renders its `value` prop and ignores snippet children, so every label written
 * as `<Text>{expr}</Text>` painted an empty string. These assertions read the rendered text back
 * out of the DOM, per label.
 */

function texts(container: HTMLElement): string[] {
  return Array.from(container.querySelectorAll("text")).map((t) => t.textContent?.trim() ?? "");
}

async function textsIn(container: HTMLElement, expected: string) {
  await vi.waitFor(() => {
    expect(texts(container)).toContain(expected);
  });
}

describe("chart track labels", () => {
  it("renders the IOB/COB label on the IOB/COB track", async () => {
    const { container } = await render(Harness, { track: "iobCob" });
    await textsIn(container, "IOB/COB");
  });
});

describe("prediction overlay labels", () => {
  it("renders the prediction error label", async () => {
    const { container } = await render(Harness, {
      track: "predictions",
      predictionError: "upstream down",
    });
    await textsIn(container, "upstream down");
  });

  it("renders the boundary failure label for a render-time throw", async () => {
    const { container } = await render(Harness, {
      track: "predictions",
      predictionData: {
        timestamp: new Date("2026-01-01T00:00:00Z"),
        currentBg: 120,
        delta: 0,
        eventualBg: 140,
        iob: 1,
        cob: 20,
        sensitivityRatio: null,
        intervalMinutes: 5,
        curves: {
          main: [{ timestamp: Date.parse("2026-01-01T00:05:00Z"), value: 140 }],
          iobOnly: [],
          uam: [],
          cob: [],
          zeroTemp: [],
        },
      } satisfies PredictionData,
      glucoseScale: () => {
        throw new Error("scale exploded");
      },
    });

    // A thrown Error carries no server-written reason, so the boundary falls
    // back to the shared sentence rather than the exception text.
    await textsIn(container, predictionsUnavailable());
  });
});

describe("GlucoseResponseChart annotations", () => {
  const glucoseData = [
    {
      time: new Date("2026-01-01T00:00:00Z"),
      sgv: 90,
      color: "var(--glucose-in-range)",
    },
    {
      time: new Date("2026-01-01T00:30:00Z"),
      sgv: 240,
      color: "var(--glucose-high)",
    },
    {
      time: new Date("2026-01-01T01:00:00Z"),
      sgv: 150,
      color: "var(--glucose-in-range)",
    },
  ];

  it("renders the centre label plus peak and nadir readouts", async () => {
    const { container } = await render(GlucoseResponseChart, {
      glucoseData,
      centerTime: new Date("2026-01-01T00:30:00Z"),
      thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 },
      label: "Breakfast",
    });

    await textsIn(container, "Breakfast");
    await textsIn(container, "240");
    await textsIn(container, "90");
  });

  it("positions the annotations inside the plot area", async () => {
    // x/y used to be handed the raw epoch millis and mg/dL, which put every
    // annotation billions of pixels off canvas.
    const { container } = await render(GlucoseResponseChart, {
      glucoseData,
      centerTime: new Date("2026-01-01T00:30:00Z"),
      thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250 },
      label: "Breakfast",
    });

    await textsIn(container, "Breakfast");
    const label = Array.from(container.querySelectorAll("text")).find(
      (t) => t.textContent?.trim() === "Breakfast"
    );
    expect(Number(label?.getAttribute("x"))).toBeLessThan(10_000);
    expect(Number(label?.getAttribute("y"))).toBeLessThan(10_000);
  });
});
