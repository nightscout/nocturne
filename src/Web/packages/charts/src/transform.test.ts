import { describe, it, expect } from "vitest";
import { overrideName, transformChartData } from "./transform";
import {
  BasalDeliveryOrigin,
  DeviceEventType,
  LegacyConsumableKind,
  MissingTherapySetting,
} from "./enums";

const noLimits = { maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0 };

describe("transformChartData", () => {
  it("turns mills into dates and keeps glucose in mg/dL", () => {
    const data = transformChartData({
      ...noLimits,
      glucoseData: [{ time: 1_700_000_000_000, sgv: 120, direction: "Flat", dataSource: "dexcom" }],
      iobSeries: [{ timestamp: 1_700_000_300_000, value: 1.5 }],
    });

    expect(data.glucoseData).toEqual([
      {
        time: new Date(1_700_000_000_000),
        sgv: 120,
        direction: "Flat",
        dataSource: "dexcom",
        startsRun: false,
        color: "var(--glucose-in-range)",
      },
    ]);
    expect(data.iobSeries).toEqual([{ time: new Date(1_700_000_300_000), value: 1.5 }]);
  });

  it("carries the server's run starts and gap limit, and no run start where it sent none", () => {
    const data = transformChartData({
      ...noLimits,
      glucoseGapLimitMinutes: 15,
      glucoseData: [
        { time: 1_000, sgv: 100 },
        { time: 2_000, sgv: 100, startsRun: true },
      ],
    });

    expect(data.glucoseData.map((p) => p.startsRun)).toEqual([false, true]);
    expect(data.glucoseGapLimitMinutes).toBe(15);
    expect(transformChartData(noLimits).glucoseGapLimitMinutes).toBe(0);
  });

  it("keeps the server's axis limits as sent, with no limit of its own", () => {
    const data = transformChartData({ maxBasalRate: 1.7, maxIob: 4.2, minIob: -0.6, maxCob: 80 });

    expect([data.maxBasalRate, data.maxIob, data.minIob, data.maxCob]).toEqual([
      1.7, 4.2, -0.6, 80,
    ]);
  });

  it("says why an IOB is unknown only when the server does", () => {
    expect(transformChartData({ ...noLimits, noInsulinActionTime: true }).noInsulinActionTime).toBe(
      true
    );
    expect(
      transformChartData({ ...noLimits, noInsulinActionTime: false }).noInsulinActionTime
    ).toBe(false);
    expect(transformChartData(noLimits).noInsulinActionTime).toBe(false);
  });

  it("carries every setting the server says an unknown COB lacked, and none when it gives none", () => {
    const missing = [MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate];
    expect(
      transformChartData({ ...noLimits, cobMissingSettings: missing }).cobMissingSettings
    ).toEqual(missing);
    expect(transformChartData(noLimits).cobMissingSettings).toEqual([]);
  });

  it("keeps an unknown IOB or COB as null so the lane draws a gap, never 0", () => {
    const data = transformChartData({
      ...noLimits,
      iobSeries: [
        { timestamp: 1, value: null },
        { timestamp: 2, value: 0 },
      ],
      cobSeries: [
        { timestamp: 1, value: null },
        { timestamp: 2, value: 20 },
      ],
    });

    expect(data.iobSeries.map((p) => p.value)).toEqual([null, 0]);
    expect(data.cobSeries.map((p) => p.value)).toEqual([null, 20]);
  });

  it("colours each reading by the payload's own thresholds", () => {
    const data = transformChartData({
      ...noLimits,
      thresholds: { veryLow: 54, low: 80, high: 160, veryHigh: 250 },
      glucoseData: [
        { time: 0, sgv: 75 },
        { time: 1, sgv: 170 },
      ],
    });

    expect(data.glucoseData.map((p) => p.color)).toEqual([
      "var(--glucose-low)",
      "var(--glucose-high)",
    ]);
  });

  it("resolves the API's colour names to custom properties, with defaults", () => {
    const data = transformChartData({
      ...noLimits,
      basalSeries: [
        {
          timestamp: 0,
          rate: 0.8,
          origin: BasalDeliveryOrigin.Algorithm,
          fillColor: "insulin-temp-basal",
        },
      ],
      deviceEventMarkers: [
        { time: 0, eventType: DeviceEventType.PodChange, renewal: LegacyConsumableKind.Site },
      ],
      pumpModeSpans: [{ startMills: 0, state: "Automatic", color: "pump-mode-automatic" }],
    });

    expect(data.basalSeries[0]).toMatchObject({
      fillColor: "var(--insulin-temp-basal)",
      strokeColor: "var(--insulin-basal)",
      origin: "Algorithm",
    });
    expect(data.deviceEventMarkers[0].color).toBe("var(--muted-foreground)");
    expect(data.deviceEventMarkers[0].renewal).toBe(LegacyConsumableKind.Site);
    expect(data.pumpModeSpans[0]).toMatchObject({
      startTime: new Date(0),
      endTime: null,
      color: "var(--pump-mode-automatic)",
    });
  });

  it("keeps a temporary target's bounds in mg/dL and its reason", () => {
    const data = transformChartData({
      ...noLimits,
      temporaryTargetSpans: [
        {
          id: "eating-soon",
          startMills: 0,
          endMills: 2_700_000,
          low: 72,
          high: 72,
          reason: "Eating Soon",
        },
        { id: "open", startMills: 3_600_000, low: 90, high: 110 },
      ],
    });

    expect(data.temporaryTargetSpans).toEqual([
      {
        id: "eating-soon",
        startTime: new Date(0),
        endTime: new Date(2_700_000),
        low: 72,
        high: 72,
        reason: "Eating Soon",
      },
      {
        id: "open",
        startTime: new Date(3_600_000),
        endTime: null,
        low: 90,
        high: 110,
        reason: null,
      },
    ]);
  });

  it("fills absent series", () => {
    const data = transformChartData(noLimits);

    expect(data.glucoseData).toEqual([]);
    expect(data.temporaryTargetSpans).toEqual([]);
    expect(data.bolusMarkers).toEqual([]);
    expect(data.basalDeliverySpans).toEqual([]);
    expect(data.lastPumpSyncMills).toBeNull();
  });

  it.each([0, 0.45, 6.2])(
    "scales the basal axis to the server's maximum rate, %s U/h",
    (maxBasalRate) => {
      const data = transformChartData({ ...noLimits, maxBasalRate });

      expect(data.maxBasalRate).toBe(maxBasalRate);
      expect(data).not.toHaveProperty("defaultBasalRate");
    }
  );
});

describe("an override's name", () => {
  const span = (metadata?: Record<string, unknown>) => ({ state: "Custom", metadata });

  it.each([
    ["the name a device status gives", { name: "Running", reason: "other" }, "Running"],
    ["what a treatment displays", { reasonDisplay: "Soccer", reason: "soccer" }, "Soccer"],
    ["a treatment's reason", { reason: "Hike" }, "Hike"],
    ["its state when the names are blank", { name: " ", reasonDisplay: "" }, "Custom"],
    ["its state when the names are not words", { name: 3, reason: { a: 1 } }, "Custom"],
    ["its state without metadata", undefined, "Custom"],
  ])("is %s", (_, metadata, name) => {
    expect(overrideName(span(metadata))).toBe(name);

    const { overrideSpans, pumpModeSpans } = transformChartData({
      ...noLimits,
      overrideSpans: [span(metadata)],
      pumpModeSpans: [span(metadata)],
    });
    expect(overrideSpans[0].state).toBe(name);
    expect(pumpModeSpans[0].state).toBe("Custom");
  });
});
