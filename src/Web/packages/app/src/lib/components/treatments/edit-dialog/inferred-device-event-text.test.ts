import { describe, expect, it } from "vitest";
import { DeviceEventType } from "#lib/api/index.js";
import { inferredDeviceEventText } from "./inferred-device-event-text.svelte";

describe("inferredDeviceEventText", () => {
  it("says a reservoir change is estimated from the reservoir level", () => {
    expect(inferredDeviceEventText(DeviceEventType.ReservoirChange)).toBe(
      "Estimated from the reservoir level. The time is approximate."
    );
  });

  it("says a pump battery change is estimated from the battery level", () => {
    expect(inferredDeviceEventText(DeviceEventType.PumpBatteryChange)).toBe(
      "Estimated from the battery level. The time is approximate."
    );
  });

  it("says a sensor start is inferred from the warm-up gap", () => {
    expect(inferredDeviceEventText(DeviceEventType.SensorStart)).toContain(
      "warm-up gap"
    );
  });
});
