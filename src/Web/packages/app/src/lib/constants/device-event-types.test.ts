import { describe, expect, it } from "vitest";
import { DeviceEventType } from "#lib/api/index.js";
import {
  DEVICE_EVENT_TYPES,
  getDeviceEventTypeLabel,
  getNightscoutEventTypeLabel,
} from "./device-event-types.svelte";

describe("device event type labels", () => {
  it("labels a stored kind this build does not know as an unknown device event", () => {
    expect(getDeviceEventTypeLabel(DeviceEventType.Unknown)).toBe("Unknown device event");
  });

  it("does not offer Unknown as a kind to record", () => {
    expect(DEVICE_EVENT_TYPES).not.toContain(DeviceEventType.Unknown);
  });

  it("shows a Nightscout event named Unknown as received", () => {
    expect(getNightscoutEventTypeLabel("Unknown")).toBe("Unknown");
  });
});
