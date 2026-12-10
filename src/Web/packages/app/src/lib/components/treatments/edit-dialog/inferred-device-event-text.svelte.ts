import { DeviceEventType } from "#lib/api/index.js";

/** What an inferred device event of this type was inferred from. */
export function inferredDeviceEventText(
  eventType: DeviceEventType | undefined
): string {
  switch (eventType) {
    case DeviceEventType.ReservoirChange:
      return "Estimated from the reservoir level. The time is approximate.";
    case DeviceEventType.PumpBatteryChange:
      return "Estimated from the battery level. The time is approximate.";
    default:
      return "Nocturne inferred this sensor start from the warm-up gap in your CGM's readings. Correct the time if it is off, or delete it if this was not a sensor change.";
  }
}
