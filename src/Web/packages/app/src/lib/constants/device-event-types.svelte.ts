import { DeviceEventType, LegacyConsumableKind } from "#lib/api/index.js";
import { labelFor } from "#lib/components/ui/enum-value.js";
import { isOneOf } from "#lib/utils/type-guards.js";

/**
 * The DeviceEventType values a person can record, in display order: every one but `Unknown`, which
 * only a read gives.
 */
export const DEVICE_EVENT_TYPES: readonly DeviceEventType[] = [
  DeviceEventType.SensorStart,
  DeviceEventType.SensorChange,
  DeviceEventType.SensorStop,
  DeviceEventType.SiteChange,
  DeviceEventType.InsulinChange,
  DeviceEventType.PumpBatteryChange,
  DeviceEventType.PodChange,
  DeviceEventType.ReservoirChange,
  DeviceEventType.CannulaChange,
  DeviceEventType.TransmitterSensorInsert,
  DeviceEventType.PodActivated,
  DeviceEventType.PodDeactivated,
  DeviceEventType.PumpSuspend,
  DeviceEventType.PumpResume,
  DeviceEventType.Priming,
  DeviceEventType.TubePriming,
  DeviceEventType.NeedlePriming,
  DeviceEventType.Rewind,
  DeviceEventType.DateChanged,
  DeviceEventType.TimeChanged,
  DeviceEventType.BolusMaxChanged,
  DeviceEventType.BasalMaxChanged,
  DeviceEventType.ProfileSwitch,
];

/** Built per call so wuchale reads them in the current locale. */
function deviceEventTypeLabels(): Record<DeviceEventType, string> {
  return {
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
}

/** Get the human-readable label for a device event type, falling back to the raw value. */
export function getDeviceEventTypeLabel(type: string | undefined): string {
  if (!type) return "";
  return labelFor(deviceEventTypeLabels(), type) ?? type;
}

const RENEWAL_EVENT: Record<LegacyConsumableKind, DeviceEventType> = {
  [LegacyConsumableKind.Sensor]: DeviceEventType.SensorChange,
  [LegacyConsumableKind.Site]: DeviceEventType.SiteChange,
  [LegacyConsumableKind.Reservoir]: DeviceEventType.ReservoirChange,
  [LegacyConsumableKind.PumpBattery]: DeviceEventType.PumpBatteryChange,
};

/** What an event renews, named as the change of it: a pod start is a site change. */
export function getRenewalLabel(renewal: LegacyConsumableKind): string {
  return getDeviceEventTypeLabel(RENEWAL_EVENT[renewal]);
}

/**
 * The label for a Nightscout treatment event name (`Sensor Start`), which is how the tracker
 * endpoints name device events. Each of those names is its DeviceEventType member with spaces
 * between the words; a name with no such member is shown as received.
 */
export function getNightscoutEventTypeLabel(name: string | undefined): string {
  if (!name) return "";
  const type = name.replaceAll(" ", "");
  return isOneOf(DEVICE_EVENT_TYPES, type) ? deviceEventTypeLabels()[type] : name;
}
