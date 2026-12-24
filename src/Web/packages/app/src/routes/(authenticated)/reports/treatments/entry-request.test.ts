import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { BolusType, DeviceEventType, GlucoseType, GlucoseUnit } from "#lib/api/index.js";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { toCreateEntryInput, toUpdateEntryInput } from "./entry-request";

const injection = (units?: number): EntryRecord => ({
  kind: "basalInjection",
  data: { id: "injection-1", mills: 1_797_000_000_000, units },
});

describe("a long-acting injection", () => {
  it("is sent with its units", () => {
    expect(toCreateEntryInput(injection(18)).data).toMatchObject({ units: 18 });
    expect(toUpdateEntryInput(injection(18)).data).toMatchObject({ units: 18 });
  });

  it("is not sent without units", () => {
    expect(() => toCreateEntryInput(injection())).toThrow();
    expect(() => toUpdateEntryInput(injection())).toThrow();
  });
});

describe("the whole request of a record", () => {
  const original = process.env.TZ;
  beforeEach(() => {
    process.env.TZ = "Asia/Kolkata";
  });
  afterEach(() => {
    if (original === undefined) delete process.env.TZ;
    else process.env.TZ = original;
  });

  const stored = {
    id: "record-1",
    mills: 1_797_000_000_000,
    device: "pump-a",
    dataSource: "glooko",
  };
  const sent = { timestamp: "2026-12-11T14:40:00.000Z", utcOffset: 330, app: "Nocturne Web" };
  const kept = { ...sent, app: expect.any(String), device: "pump-a", dataSource: "glooko" };

  const bolus: EntryRecord = {
    kind: "bolus",
    data: {
      ...stored,
      insulin: 4,
      programmed: 4.5,
      delivered: 3.5,
      bolusType: BolusType.Square,
      duration: 90,
      automatic: true,
      insulinType: "Fiasp",
      insulinContext: { patientInsulinId: "insulin-1", insulinName: "Fiasp" },
      bolusCalculationId: "calculation-1",
      apsSnapshotId: "snapshot-1",
      correlationId: "group-1",
    },
  };
  const bolusFields = {
    insulin: 4,
    programmed: 4.5,
    delivered: 3.5,
    duration: 90,
    automatic: true,
    insulinType: "Fiasp",
    patientInsulinId: "insulin-1",
    correlationId: "group-1",
  };
  const carbFields = { carbs: 45, carbTime: 15, absorptionTime: 180, correlationId: "group-1" };
  const bgFields = { glucose: 5.5, units: GlucoseUnit.Mmol, glucoseType: GlucoseType.Sensor };
  const noteFields = { text: "Walk", eventType: "Exercise", isAnnouncement: true };
  const eventFields = { eventType: DeviceEventType.SensorStart, notes: "Left arm" };

  it.each<{ record: EntryRecord; created: object; updated: object }>([
    {
      record: bolus,
      created: { ...bolusFields, bolusType: "Square" },
      updated: {
        ...bolusFields,
        bolusCalculationId: "calculation-1",
        apsSnapshotId: "snapshot-1",
      },
    },
    {
      record: { kind: "carbs", data: { ...stored, ...carbFields } },
      created: carbFields,
      updated: carbFields,
    },
    {
      record: { kind: "bgCheck", data: { ...stored, ...bgFields, mgdl: 99 } },
      created: { glucose: 5.5, units: "Mmol", glucoseType: "Sensor" },
      updated: { glucose: 5.5, units: "Mmol", glucoseType: "Sensor" },
    },
    {
      record: { kind: "note", data: { ...stored, ...noteFields } },
      created: noteFields,
      updated: noteFields,
    },
    {
      record: { kind: "deviceEvent", data: { ...stored, ...eventFields } },
      created: { eventType: "SensorStart", notes: "Left arm" },
      updated: { eventType: "SensorStart", notes: "Left arm" },
    },
  ])("has each field of a $record.kind under its own name", ({ record, created, updated }) => {
    expect(toCreateEntryInput(record)).toEqual({
      kind: record.kind,
      data: { ...sent, ...created },
    });
    expect(toUpdateEntryInput(record)).toEqual({
      kind: record.kind,
      id: "record-1",
      data: { ...kept, ...updated },
    });
  });

  it("keeps the insulin that a pump reported as not absorbed when a bolus is edited", () => {
    const record: EntryRecord = {
      kind: "bolus",
      data: { ...stored, insulin: 4, unabsorbed: 0.4 },
    };

    expect(toUpdateEntryInput(record).data).toMatchObject({ unabsorbed: 0.4 });
  });

  it("keeps the stored offset, also when it is 0", () => {
    const record: EntryRecord = { kind: "note", data: { ...stored, utcOffset: 0, text: "Walk" } };

    expect(toCreateEntryInput(record).data).toMatchObject({ utcOffset: 0 });
    expect(toUpdateEntryInput(record).data).toMatchObject({ utcOffset: 0 });
  });
});
