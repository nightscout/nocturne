import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import { ChartLegend } from "@nocturne/charts";
import { resolveChartThresholds } from "@nocturne/charts/core";
import { LegacyConsumableKind, SystemEventType } from "#lib/api/index.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { glucoseChartLabels } from "./chart-labels.svelte";

function createDefaultProps(
  overrides: Partial<Parameters<typeof ChartLegend>[1]> = {}
): Parameters<typeof ChartLegend>[1] {
  return {
    glucoseUnits: "mg/dl",
    locale: "en-US",
    labels: glucoseChartLabels(),
    glucoseData: [],
    thresholds: resolveChartThresholds(),
    showBasal: true,
    showIob: true,
    showCob: true,
    showBolus: true,
    showCarbs: true,
    showPumpModes: true,
    showAlarms: true,
    showScheduledTrackers: true,
    showOverrideSpans: true,
    showProfileSpans: true,
    showActivitySpans: true,
    onToggleBasal: vi.fn(),
    onToggleIob: vi.fn(),
    onToggleCob: vi.fn(),
    onToggleBolus: vi.fn(),
    onToggleCarbs: vi.fn(),
    onTogglePumpModes: vi.fn(),
    onToggleAlarms: vi.fn(),
    onToggleScheduledTrackers: vi.fn(),
    onToggleOverrideSpans: vi.fn(),
    onToggleProfileSpans: vi.fn(),
    onToggleActivitySpans: vi.fn(),
    deviceEventMarkers: [],
    systemEvents: [],
    pumpModeSpans: [],
    scheduledTrackerMarkers: [],
    currentPumpMode: undefined,
    uniquePumpModes: [],
    expandedPumpModes: false,
    onToggleExpandedPumpModes: vi.fn(),
    ...overrides,
  };
}

describe("ChartLegend", () => {
  it("always shows 'In range' indicator", async () => {
    await render(ChartLegend, createDefaultProps());

    await expect.element(page.getByText("In range")).toBeVisible();
  });

  it("shows 'Very high' when glucose data has values above veryHighThreshold", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        glucoseData: [{ sgv: 300 }, { sgv: 120 }],
      })
    );

    await expect.element(page.getByText("Very high")).toBeVisible();
  });

  it("does not show 'Very high' when no values exceed veryHighThreshold", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        glucoseData: [{ sgv: 200 }, { sgv: 120 }],
      })
    );

    await expect.element(page.getByText("Very high")).not.toBeInTheDocument();
  });

  it("shows core toggle labels: Basal, IOB, COB, Bolus, Carbs", async () => {
    await render(ChartLegend, createDefaultProps());

    await expect.element(page.getByText("Basal")).toBeVisible();
    await expect.element(page.getByText("IOB")).toBeVisible();
    await expect.element(page.getByText("COB")).toBeVisible();
    await expect.element(page.getByText("Bolus")).toBeVisible();
    await expect.element(page.getByText("Carbs")).toBeVisible();
  });

  it("shows Overrides, Profile, Activity toggles", async () => {
    await render(ChartLegend, createDefaultProps());

    await expect.element(page.getByText("Overrides")).toBeVisible();
    await expect.element(page.getByText("Profile")).toBeVisible();
    await expect.element(page.getByText("Activity")).toBeVisible();
  });

  it("shows each renewal's entry for any marker that renews it", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        deviceEventMarkers: [
          { renewal: LegacyConsumableKind.Sensor, color: "var(--glucose-in-range)" },
          { renewal: LegacyConsumableKind.Site, color: "var(--insulin-bolus)" },
          { renewal: LegacyConsumableKind.Reservoir, color: "var(--insulin-basal)" },
          { renewal: LegacyConsumableKind.PumpBattery, color: "var(--carbs)" },
        ],
      })
    );

    await expect.element(page.getByText("Sensor")).toBeVisible();
    await expect.element(page.getByText("Site")).toBeVisible();
    await expect.element(page.getByText("Reservoir")).toBeVisible();
    await expect.element(page.getByText("Battery")).toBeVisible();
  });

  it("shows only the entry of what the markers renew", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        deviceEventMarkers: [
          { renewal: LegacyConsumableKind.Site, color: "var(--insulin-bolus)" },
          { color: "var(--glucose-low)" },
        ],
      })
    );

    await expect.element(page.getByText("Site")).toBeVisible();
    await expect.element(page.getByText("Sensor")).not.toBeInTheDocument();
    await expect.element(page.getByText("Reservoir")).not.toBeInTheDocument();
    await expect.element(page.getByText("Battery")).not.toBeInTheDocument();
  });

  it("draws a renewal's entry in the colour served with its markers", async () => {
    const { container } = await render(
      ChartLegend,
      createDefaultProps({
        deviceEventMarkers: [{ renewal: LegacyConsumableKind.Site, color: "var(--glucose-high)" }],
      })
    );

    await expect.element(page.getByText("Site")).toBeVisible();
    const entry = [...container.querySelectorAll("span")].find((s) => s.textContent === "Site");
    const fills = [...(entry?.parentElement?.querySelectorAll("path") ?? [])].map((p) =>
      p.getAttribute("fill")
    );
    expect(fills).not.toHaveLength(0);
    expect(new Set(fills)).toEqual(new Set(["var(--glucose-high)"]));
  });

  it("does not show device event legends when no relevant markers", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        deviceEventMarkers: [],
      })
    );

    await expect.element(page.getByText("Sensor")).not.toBeInTheDocument();
    await expect.element(page.getByText("Site")).not.toBeInTheDocument();
    await expect.element(page.getByText("Reservoir")).not.toBeInTheDocument();
    await expect.element(page.getByText("Battery")).not.toBeInTheDocument();
  });

  it("shows alarm count when system events are present", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        systemEvents: [
          { id: "1", eventType: SystemEventType.Alarm, color: "red" },
          { id: "2", eventType: SystemEventType.Alarm, color: "red" },
        ],
      })
    );

    await expect.element(page.getByText("Alarms (2)")).toBeVisible();
  });

  it("names each range's printed bounds in the units it is given, not the viewer's", async () => {
    glucoseUnits.current = "mg/dl";
    await render(
      ChartLegend,
      createDefaultProps({
        glucoseUnits: "mmol",
        glucoseData: [{ sgv: 300 }, { sgv: 200 }, { sgv: 60 }, { sgv: 40 }],
      })
    );

    for (const bounds of [
      "3.9–10.0",
      ">13.9",
      ">10.0",
      "<3.9",
      "<3.0",
      "Range limits 3.9 / 10.0",
    ]) {
      await expect.element(page.getByText(bounds, { exact: true })).toBeInTheDocument();
    }
    await expect.element(page.getByText("70–180", { exact: true })).not.toBeInTheDocument();
  });

  it("writes the range and target edges with the decimal mark of the regional format", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        glucoseUnits: "mmol",
        locale: "de-DE",
        thresholds: {
          veryLow: 54,
          low: 70,
          high: 180,
          veryHigh: 250,
          targetLow: 90,
          targetHigh: 126,
        },
      })
    );

    await expect.element(page.getByText("3,9–10,0", { exact: true })).toBeInTheDocument();
    await expect.element(page.getByText(/Target 5,0–7,0/)).toBeInTheDocument();
  });

  it("writes a single bound with the trailing zero and the decimal mark of the regional format", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        glucoseUnits: "mmol",
        locale: "de-DE",
        glucoseData: [{ sgv: 200 }, { sgv: 60 }],
      })
    );

    for (const bounds of [">10,0", "<3,9", "Range limits 3,9 / 10,0"]) {
      await expect.element(page.getByText(bounds, { exact: true })).toBeInTheDocument();
    }
  });

  it("names no range, no limit and no target while the thresholds are not known", async () => {
    await render(
      ChartLegend,
      createDefaultProps({
        thresholds: null,
        glucoseData: [{ sgv: 300 }, { sgv: 200 }, { sgv: 60 }, { sgv: 40 }],
      })
    );

    await expect.element(page.getByText("Bolus")).toBeVisible();
    for (const name of [/range/i, /high/i, /low/i, /target/i])
      expect(page.getByText(name).elements()).toHaveLength(0);
  });

  it("names no pump mode when there is no mode data", async () => {
    await render(ChartLegend, createDefaultProps());

    await expect.element(page.getByText("Profile")).toBeVisible();
    expect(page.getByText("Automatic").elements()).toHaveLength(0);
  });

  it("shows how old a mode is that is not known to be current", async () => {
    await render(
      ChartLegend,
      createDefaultProps({ currentPumpMode: "Automatic", currentPumpModeAge: "3h ago" })
    );

    await expect.element(page.getByText("Automatic, 3h ago")).toBeVisible();
  });

  it("words the pump modes, current, listed and printed", async () => {
    const { container } = await render(
      ChartLegend,
      createDefaultProps({
        labels: { ...glucoseChartLabels(), spanState: (state: string) => `(${state})` },
        currentPumpMode: "EaseOff",
        uniquePumpModes: ["EaseOff", "Limited"],
        pumpModeSpans: [{ state: "EaseOff" }, { state: "Limited" }],
        expandedPumpModes: true,
      })
    );

    await expect.element(page.getByText("(EaseOff)").first()).toBeVisible();
    const worded = [...container.querySelectorAll("span")]
      .map((span) => span.textContent.trim())
      .filter((text) => /EaseOff|Limited/.test(text));
    expect(worded).toEqual(["(EaseOff)", "(EaseOff)", "(Limited)", "(Limited)"]);
  });
});
