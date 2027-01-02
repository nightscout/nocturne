import { describe, expect, it } from "vitest";
import { BolusType, DeviceEventType, GlucoseType, GlucoseUnit } from "#lib/api/index.js";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { STORED_ENTRIES } from "#lib/components/entries/stored-entry-fixtures.js";
import { toCreateEntryInput, toUpdateEntryInput } from "./entry-request";

const ZONE = "America/New_York";

const injection = (units?: number): EntryRecord => ({
  kind: "basalInjection",
  data: { id: "injection-1", mills: 1_797_000_000_000, units },
});

describe("a long-acting injection", () => {
  it("is sent with its units", () => {
    expect(toCreateEntryInput(injection(18), ZONE).data).toMatchObject({ units: 18 });
    expect(toUpdateEntryInput(injection(18), injection(18)).data).toMatchObject({ units: 18 });
  });

  it("is not sent without units", () => {
    expect(() => toCreateEntryInput(injection(), ZONE)).toThrow();
    expect(() => toUpdateEntryInput(injection(), injection())).toThrow();
  });
});

describe("the whole request of a new record", () => {
  const patientZone = "Asia/Kolkata";

  const stored = {
    id: "record-1",
    mills: 1_797_000_000_000,
    device: "pump-a",
    dataSource: "glooko",
  };
  const sent = { timestamp: "2026-12-11T14:40:00.000Z", utcOffset: 330, app: "Nocturne Web" };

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
  const carbFields = { carbs: 45, carbTime: 15, absorptionTime: 180, correlationId: "group-1" };
  const bgFields = { glucose: 5.5, units: GlucoseUnit.Mmol, glucoseType: GlucoseType.Sensor };
  const noteFields = { text: "Walk", eventType: "Exercise", isAnnouncement: true };
  const eventFields = { eventType: DeviceEventType.SensorStart, notes: "Left arm" };

  it.each<{ record: EntryRecord; created: object }>([
    {
      record: bolus,
      created: {
        insulin: 4,
        programmed: 4.5,
        delivered: 3.5,
        bolusType: "Square",
        duration: 90,
        automatic: true,
        insulinType: "Fiasp",
        patientInsulinId: "insulin-1",
        correlationId: "group-1",
      },
    },
    { record: { kind: "carbs", data: { ...stored, ...carbFields } }, created: carbFields },
    {
      record: { kind: "bgCheck", data: { ...stored, ...bgFields, mgdl: 99 } },
      created: { glucose: 5.5, units: "Mmol", glucoseType: "Sensor" },
    },
    { record: { kind: "note", data: { ...stored, ...noteFields } }, created: noteFields },
    {
      record: { kind: "deviceEvent", data: { ...stored, ...eventFields } },
      created: { eventType: "SensorStart", notes: "Left arm" },
    },
  ])("has each field of a new $record.kind under its own name", ({ record, created }) => {
    expect(toCreateEntryInput(record, patientZone)).toEqual({
      kind: record.kind,
      data: { ...sent, ...created },
    });
  });

  it("keeps the stored offset, also when it is 0", () => {
    const record: EntryRecord = { kind: "note", data: { ...stored, utcOffset: 0, text: "Walk" } };

    expect(toCreateEntryInput(record, patientZone).data).toMatchObject({ utcOffset: 0 });
    expect(toUpdateEntryInput(record, record).data).toMatchObject({ utcOffset: 0 });
  });
});

it("keeps the app that stored a record on an edit, and names itself on a new one", () => {
  const { record } = STORED_ENTRIES.carbs;

  expect(toUpdateEntryInput(record, record)).toMatchObject({
    kind: "carbs",
    id: record.data.id,
    data: { app: "Loop", device: "pump-1", fatGrams: 12, proteinGrams: 20 },
  });
  expect(toCreateEntryInput(record, ZONE).data.app).toBe("Nocturne Web");
});

it("stores a new record with the patient's offset at its time, and keeps one it already has", () => {
  const offsetAt = (iso: string, utcOffset?: number) =>
    toCreateEntryInput(
      { kind: "note", data: { mills: Date.parse(iso), text: "x", utcOffset } },
      ZONE
    ).data.utcOffset;

  expect(offsetAt("2026-01-15T12:00:00Z")).toBe(-300);
  expect(offsetAt("2026-07-15T12:00:00Z")).toBe(-240);
  expect(offsetAt("2026-07-15T12:00:00Z", 0)).toBe(0);
});
