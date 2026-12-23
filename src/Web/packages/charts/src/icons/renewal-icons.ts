import type { Component } from "svelte";
import type { LegacyConsumableKind } from "../enums.js";
import type { IconProps } from "./types.js";
import SensorIcon from "./SensorIcon.svelte";
import SiteChangeIcon from "./SiteChangeIcon.svelte";
import ReservoirIcon from "./ReservoirIcon.svelte";
import BatteryIcon from "./BatteryIcon.svelte";

/** The icon of each thing a device event renews, wherever a renewal is drawn. */
export const renewalIcons: Record<LegacyConsumableKind, Component<IconProps>> = {
  Sensor: SensorIcon,
  Site: SiteChangeIcon,
  Reservoir: ReservoirIcon,
  PumpBattery: BatteryIcon,
};
