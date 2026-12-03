import { describe, it, expect } from "vitest";
import { transformChartData } from "./transform";
import { BasalDeliveryOrigin, DeviceEventType } from "./enums";

describe("transformChartData", () => {
  it("turns mills into dates and keeps glucose in mg/dL", () => {
    const data = transformChartData({
      maxBasalRate: 0,
      glucoseData: [{ time: 1_700_000_000_000, sgv: 120, direction: "Flat", dataSource: "dexcom" }],
      iobSeries: [{ timestamp: 1_700_000_300_000, value: 1.5 }],
    });

    expect(data.glucoseData).toEqual([
      {
        time: new Date(1_700_000_000_000),
        sgv: 120,
        direction: "Flat",
        dataSource: "dexcom",
        color: "var(--glucose-in-range)",
      },
    ]);
    expect(data.iobSeries).toEqual([{ time: new Date(1_700_000_300_000), value: 1.5 }]);
  });

  it("keeps an unknown IOB or COB as null so the lane draws a gap, never 0", () => {
    const data = transformChartData({
      maxBasalRate: 0,
      iobSeries: [{ timestamp: 1, value: null }, { timestamp: 2, value: 0 }],
      cobSeries: [{ timestamp: 1, value: null }, { timestamp: 2, value: 20 }],
    });

    expect(data.iobSeries.map((p) => p.value)).toEqual([null, 0]);
    expect(data.cobSeries.map((p) => p.value)).toEqual([null, 20]);
  });

  it("colours each reading by the payload's own thresholds", () => {
    const data = transformChartData({
      maxBasalRate: 0,
      thresholds: { veryLow: 54, low: 80, high: 160, veryHigh: 250 },
      glucoseData: [{ time: 0, sgv: 75 }, { time: 1, sgv: 170 }],
    });

    expect(data.glucoseData.map((p) => p.color)).toEqual([
      "var(--glucose-low)",
      "var(--glucose-high)",
    ]);
  });

  it("resolves the API's colour names to custom properties, with defaults", () => {
    const data = transformChartData({
      maxBasalRate: 0,
      basalSeries: [{ timestamp: 0, rate: 0.8, origin: BasalDeliveryOrigin.Algorithm, fillColor: "insulin-temp-basal" }],
      deviceEventMarkers: [{ time: 0, eventType: DeviceEventType.SiteChange }],
      pumpModeSpans: [{ startMills: 0, state: "Automatic", color: "pump-mode-automatic" }],
    });

    expect(data.basalSeries[0]).toMatchObject({
      fillColor: "var(--insulin-temp-basal)",
      strokeColor: "var(--insulin-basal)",
      origin: "Algorithm",
    });
    expect(data.deviceEventMarkers[0].color).toBe("var(--muted-foreground)");
    expect(data.pumpModeSpans[0]).toMatchObject({
      startTime: new Date(0),
      endTime: null,
      color: "var(--pump-mode-automatic)",
    });
  });

  it("keeps a temporary target's bounds in mg/dL and its reason", () => {
    const data = transformChartData({
      maxBasalRate: 0,
      temporaryTargetSpans: [
        { id: "eating-soon", startMills: 0, endMills: 2_700_000, low: 72, high: 72, reason: "Eating Soon" },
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
      { id: "open", startTime: new Date(3_600_000), endTime: null, low: 90, high: 110, reason: null },
    ]);
  });

  it("fills absent series and scales with the defaults the chart draws with", () => {
    const data = transformChartData({ maxBasalRate: 0 });

    expect(data.glucoseData).toEqual([]);
    expect(data.temporaryTargetSpans).toEqual([]);
    expect(data.bolusMarkers).toEqual([]);
    expect(data.basalDeliverySpans).toEqual([]);
    expect(data.lastPumpSyncMills).toBeNull();
    expect({
      maxIob: data.maxIob,
      minIob: data.minIob,
      maxCob: data.maxCob,
    }).toEqual({ maxIob: 5, minIob: 0, maxCob: 100 });
  });

  it.each([0, 0.45, 6.2])("scales the basal axis to the server's maximum rate, %s U/h", (maxBasalRate) => {
    const data = transformChartData({ maxBasalRate });

    expect(data.maxBasalRate).toBe(maxBasalRate);
    expect(data).not.toHaveProperty("defaultBasalRate");
  });
});
