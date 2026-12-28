/** One stored record of each kind, with every field its update request takes, and that schema. */
import {
  UpdateBasalInjectionRequestSchema,
  UpdateBolusRequestSchema,
  UpdateCarbIntakeRequestSchema,
  UpsertBGCheckRequestSchema,
  UpsertDeviceEventRequestSchema,
  UpsertNoteRequestSchema,
} from "@nocturne/api-client/schemas";
import { BolusType, DeviceEventType, GlucoseType, GlucoseUnit } from "#lib/api/index.js";
import type { EntryCategoryId, EntryRecord } from "#lib/constants/entry-categories.js";
import { NOT_SENT } from "./entry-update-request";

const id = (n: number) => `0192f0e4-0000-7000-8000-0000000000${n}`;
const mills = Date.UTC(2026, 9, 27, 7, 30, 15, 250);

const header = {
  mills,
  utcOffset: -300,
  device: "pump-1",
  app: "Loop",
  dataSource: "loop",
  correlationId: id(80),
};
const insulinContext = { patientInsulinId: id(81), insulinName: "Fiasp", dia: 5, peak: 55 };

export const STORED_ENTRIES = {
  bolus: {
    schema: UpdateBolusRequestSchema,
    record: {
      kind: "bolus",
      data: {
        ...header,
        id: id(10),
        insulin: 2.5,
        programmed: 3,
        delivered: 2.5,
        bolusType: BolusType.Dual,
        automatic: true,
        duration: 45,
        immediateInsulin: 1,
        insulinType: "Fiasp",
        insulinContext,
        unabsorbed: 0.5,
        patientDeviceId: id(82),
        bolusCalculationId: id(83),
        apsSnapshotId: id(84),
      },
    },
  },
  carbs: {
    schema: UpdateCarbIntakeRequestSchema,
    record: {
      kind: "carbs",
      data: {
        ...header,
        id: id(11),
        carbs: 30,
        carbTime: 15,
        absorptionTime: 180,
        fatGrams: 12,
        proteinGrams: 20,
      },
    },
  },
  bgCheck: {
    schema: UpsertBGCheckRequestSchema,
    record: {
      kind: "bgCheck",
      data: {
        ...header,
        id: id(12),
        glucose: 6,
        units: GlucoseUnit.Mmol,
        glucoseType: GlucoseType.Sensor,
        syncIdentifier: "sync-12",
      },
    },
  },
  note: {
    schema: UpsertNoteRequestSchema,
    record: {
      kind: "note",
      data: {
        ...header,
        id: id(13),
        text: "Lunch",
        eventType: "Announcement",
        isAnnouncement: true,
        syncIdentifier: "sync-13",
      },
    },
  },
  deviceEvent: {
    schema: UpsertDeviceEventRequestSchema,
    record: {
      kind: "deviceEvent",
      data: {
        ...header,
        id: id(14),
        eventType: DeviceEventType.SensorStart,
        notes: "Arm",
        patientDeviceId: id(82),
        syncIdentifier: "sync-14",
      },
    },
  },
  basalInjection: {
    schema: UpdateBasalInjectionRequestSchema,
    record: {
      kind: "basalInjection",
      data: { ...header, id: id(15), units: 10, notes: "Evening", insulinContext },
    },
  },
} as const satisfies {
  [K in EntryCategoryId]: {
    schema: { shape: object };
    record: Extract<EntryRecord, { kind: K }>;
  };
};

export const ENTRY_KINDS = [
  "bolus",
  "carbs",
  "bgCheck",
  "note",
  "deviceEvent",
  "basalInjection",
] as const satisfies readonly EntryCategoryId[];

/**
 * The value the record holds for each field of the request's schema, less the fields the server
 * keeps. The fields come from the schema, so one added to a request fails until the record and the
 * mapping have it.
 */
export function storedValues(kind: EntryCategoryId): Record<string, unknown> {
  const { schema, record } = STORED_ENTRIES[kind];
  const held: Record<string, unknown> = {
    ...record.data,
    timestamp: new Date(mills).toISOString(),
    patientInsulinId: insulinContext.patientInsulinId,
  };
  const kept: readonly string[] = NOT_SENT[kind];
  return Object.fromEntries(
    Object.keys(schema.shape)
      .filter((field) => !kept.includes(field))
      .map((field) => [field, held[field]])
  );
}
