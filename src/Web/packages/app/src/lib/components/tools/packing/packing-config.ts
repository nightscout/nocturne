import { LegacyConsumableKind } from "#lib/api/index.js";

export const SUPPLY_CATEGORY_IDS = ["insulin", "cgm", "pump", "testing", "emergency"] as const;

export type SupplyCategoryId = (typeof SUPPLY_CATEGORY_IDS)[number];

export const SUPPLY_ITEM_IDS = [
  "rapid-pens",
  "long-pens",
  "pump-reservoirs",
  "sensors",
  "transmitters",
  "infusion-sets",
  "cannulas",
  "pump-batteries",
  "test-strips",
  "lancets",
  "alcohol-swabs",
  "control-solution",
  "glucagon",
  "glucose-tabs",
  "ketone-strips",
] as const;

export type SupplyItemId = (typeof SUPPLY_ITEM_IDS)[number];

export type SupplyItemMode = "interval" | "insulin" | "flat";

export interface SupplyItemConfig {
  id: SupplyItemId;
  /** How quantity is calculated */
  mode: SupplyItemMode;
  /** Default change interval in days (for interval mode) */
  defaultInterval?: number;
  /** Default buffer (extra count for interval/flat, percentage 0-1 for insulin) */
  defaultBuffer: number;
  /** Default container size in units (insulin mode only) */
  defaultContainerSize?: number;
  /** The kind of change whose average interval is this item's hint */
  hintRenewal?: LegacyConsumableKind;
  /** Whether this item is enabled by default */
  defaultEnabled: boolean;
}

export interface SupplyCategoryConfig {
  id: SupplyCategoryId;
  icon: string;
  items: SupplyItemConfig[];
}

export const categories: SupplyCategoryConfig[] = [
  {
    id: "insulin",
    icon: "Syringe",
    items: [
      {
        id: "rapid-pens",
        mode: "insulin",
        defaultBuffer: 0.5,
        defaultContainerSize: 300,
        defaultEnabled: true,
      },
      {
        id: "long-pens",
        mode: "insulin",
        defaultBuffer: 0.5,
        defaultContainerSize: 300,
        defaultEnabled: false,
      },
      {
        id: "pump-reservoirs",
        mode: "interval",
        defaultInterval: 3,
        defaultBuffer: 1,
        hintRenewal: LegacyConsumableKind.Reservoir,
        defaultEnabled: false,
      },
    ],
  },
  {
    id: "cgm",
    icon: "Activity",
    items: [
      {
        id: "sensors",
        mode: "interval",
        defaultInterval: 10,
        defaultBuffer: 1,
        hintRenewal: LegacyConsumableKind.Sensor,
        defaultEnabled: true,
      },
      {
        id: "transmitters",
        mode: "flat",
        defaultBuffer: 1,
        defaultEnabled: false,
      },
    ],
  },
  {
    id: "pump",
    icon: "Cpu",
    items: [
      {
        id: "infusion-sets",
        mode: "interval",
        defaultInterval: 3,
        defaultBuffer: 1,
        hintRenewal: LegacyConsumableKind.Site,
        defaultEnabled: true,
      },
      {
        id: "cannulas",
        mode: "interval",
        defaultInterval: 3,
        defaultBuffer: 1,
        hintRenewal: LegacyConsumableKind.Site,
        defaultEnabled: true,
      },
      {
        id: "pump-batteries",
        mode: "flat",
        defaultBuffer: 1,
        defaultEnabled: false,
      },
    ],
  },
  {
    id: "testing",
    icon: "TestTube",
    items: [
      {
        id: "test-strips",
        mode: "flat",
        defaultBuffer: 0,
        defaultEnabled: false,
      },
      {
        id: "lancets",
        mode: "flat",
        defaultBuffer: 0,
        defaultEnabled: false,
      },
      {
        id: "alcohol-swabs",
        mode: "flat",
        defaultBuffer: 0,
        defaultEnabled: false,
      },
      {
        id: "control-solution",
        mode: "flat",
        defaultBuffer: 0,
        defaultEnabled: false,
      },
    ],
  },
  {
    id: "emergency",
    icon: "ShieldAlert",
    items: [
      {
        id: "glucagon",
        mode: "flat",
        defaultBuffer: 0,
        defaultEnabled: true,
      },
      {
        id: "glucose-tabs",
        mode: "flat",
        defaultBuffer: 0,
        defaultEnabled: true,
      },
      {
        id: "ketone-strips",
        mode: "flat",
        defaultBuffer: 0,
        defaultEnabled: false,
      },
    ],
  },
];
