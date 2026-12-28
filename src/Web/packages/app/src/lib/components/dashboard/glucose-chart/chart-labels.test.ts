import { describe, expect, it, vi } from "vitest";

vi.mock("#lib/components/alerts/alert-labels.svelte.js", async (importOriginal) => {
  const actual =
    await importOriginal<typeof import("#lib/components/alerts/alert-labels.svelte.js")>();
  return { ...actual, pumpModeLabel: vi.fn(actual.pumpModeLabel) };
});

import {
  ChartSpanState,
  DeviceEventType,
  StateSpanCategory,
  SystemEventType,
} from "@nocturne/charts/core";
import { PumpModeState } from "#lib/api/index.js";
import { pumpModeLabel } from "#lib/components/alerts/alert-labels.svelte.js";
import { basalMayBeHidden, glucoseChartLabels } from "./chart-labels.svelte";

describe("basal time with no known rate", () => {
  it.each([
    [{}, "No basal schedule"],
    [{ isShareHost: false, limitTo24Hours: false }, "No basal schedule"],
    [{ isShareHost: true }, "Basal not known"],
    [{ limitTo24Hours: true }, "Basal not known"],
  ])("does not deny a schedule to a viewer who may lack some of the basal: %o", (viewer, label) => {
    expect(glucoseChartLabels(basalMayBeHidden(viewer)).noBasalSchedule).toBe(label);
  });
});

describe("the names of the chart's enum values", () => {
  const labels = glucoseChartLabels();

  it("words each device event as the rest of the app does", () => {
    expect(labels.deviceEvent(DeviceEventType.PumpBatteryChange)).toBe("Pump battery change");
    expect(labels.deviceEvent(DeviceEventType.Unknown)).toBe("Unknown device event");
  });

  it("words every system event", () => {
    expect(Object.values(SystemEventType).map(labels.systemEvent)).toEqual([
      "Alarm",
      "Hazard",
      "Warning",
      "Information",
    ]);
    expect(labels.systemEvent("Later" as SystemEventType)).toBe("Later");
  });

  it("words every activity, and shows one this app does not know as it came", () => {
    expect(labels.spanCategory(StateSpanCategory.Exercise)).toBe("Exercise");
    expect(labels.spanCategory(StateSpanCategory.DataExclusion)).toBe("Data exclusion");
    expect(labels.spanCategory("Later" as StateSpanCategory)).toBe("Later");
  });

  it("words every state the server names, and keeps a source's own words", () => {
    expect(Object.values(ChartSpanState).map(labels.spanState)).toEqual([
      "Automatic",
      "Limited",
      "Manual",
      "Boost",
      "Ease off",
      "Sleep",
      "Exercise",
      "Liberty",
      "Suspended",
      "Off",
      "Custom",
      "Nap",
      "Rest",
      "Unknown",
    ]);
    expect(labels.spanState("Exercise (Timed)")).toBe("Exercise (Timed)");
  });

  it("asks for the name of a pump mode, and of no other state, from the pump modes' own labels", () => {
    vi.mocked(pumpModeLabel).mockClear();
    [...Object.values(ChartSpanState), "Exercise (Timed)"].forEach(labels.spanState);

    expect(
      vi
        .mocked(pumpModeLabel)
        .mock.calls.map(([mode]) => mode)
        .sort()
    ).toEqual(Object.values(PumpModeState).sort());
  });
});
