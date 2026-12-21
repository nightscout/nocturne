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

  it("reads the same label for a Nightscout event name", () => {
    expect(getNightscoutEventTypeLabel("Transmitter Sensor Insert")).toBe(
      "Transmitter and sensor insert"
    );
  });

  // Mirror of DeviceEventsDatasetWordsTests.EveryKindHasItsWords: a change to one side fails until the other follows.
  it("words every kind as the report lanes do", () => {
    const words: Record<DeviceEventType, string> = {
      [DeviceEventType.SensorStart]: "Sensor start",
      [DeviceEventType.SensorChange]: "Sensor change",
      [DeviceEventType.SensorStop]: "Sensor stop",
      [DeviceEventType.SiteChange]: "Site change",
      [DeviceEventType.InsulinChange]: "Insulin change",
      [DeviceEventType.PumpBatteryChange]: "Pump battery change",
      [DeviceEventType.PodChange]: "Pod change",
      [DeviceEventType.ReservoirChange]: "Reservoir change",
      [DeviceEventType.CannulaChange]: "Cannula change",
      [DeviceEventType.TransmitterSensorInsert]: "Transmitter and sensor insert",
      [DeviceEventType.PodActivated]: "Pod start",
      [DeviceEventType.PodDeactivated]: "Pod stop",
      [DeviceEventType.PumpSuspend]: "Pump suspend",
      [DeviceEventType.PumpResume]: "Pump resume",
      [DeviceEventType.Priming]: "Priming",
      [DeviceEventType.TubePriming]: "Tube priming",
      [DeviceEventType.NeedlePriming]: "Needle priming",
      [DeviceEventType.Rewind]: "Rewind",
      [DeviceEventType.DateChanged]: "Pump date change",
      [DeviceEventType.TimeChanged]: "Pump time change",
      [DeviceEventType.BolusMaxChanged]: "Maximum bolus change",
      [DeviceEventType.BasalMaxChanged]: "Maximum basal change",
      [DeviceEventType.ProfileSwitch]: "Profile switch",
      [DeviceEventType.Unknown]: "Unknown device event",
    };
    const kinds = Object.values(DeviceEventType);
    expect(Object.keys(words).sort()).toEqual([...kinds].sort());
    for (const kind of kinds) expect(getDeviceEventTypeLabel(kind)).toBe(words[kind]);
  });

  it("returns a type it does not know as received", () => {
    expect(getDeviceEventTypeLabel("Unknown Kind")).toBe("Unknown Kind");
  });
});
