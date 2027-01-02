import { describe, expect, it } from "vitest";
import { UpdateBolusRequestSchema } from "@nocturne/api-client/schemas";
import {
  keepsInsulin,
  NOT_SENT,
  noteSent,
  toUpdateRequest,
  unchangedFields,
} from "./entry-update-request";
import { ENTRY_KINDS, STORED_ENTRIES, storedValues } from "./stored-entry-fixtures";

const requests: Record<(typeof ENTRY_KINDS)[number], Record<string, unknown>> = {
  bolus: toUpdateRequest.bolus(STORED_ENTRIES.bolus.record.data),
  carbs: toUpdateRequest.carbs(STORED_ENTRIES.carbs.record.data),
  bgCheck: toUpdateRequest.bgCheck(STORED_ENTRIES.bgCheck.record.data),
  note: toUpdateRequest.note(STORED_ENTRIES.note.record.data),
  deviceEvent: toUpdateRequest.deviceEvent(STORED_ENTRIES.deviceEvent.record.data),
  basalInjection: toUpdateRequest.basalInjection(STORED_ENTRIES.basalInjection.record.data),
};

describe("the update request of a stored entry", () => {
  it.each(ENTRY_KINDS)("carries every field the request of a %s takes", (kind) => {
    const { schema } = STORED_ENTRIES[kind];
    const kept: readonly string[] = NOT_SENT[kind];

    expect([...Object.keys(requests[kind]), ...kept].sort()).toEqual(
      Object.keys(schema.shape).sort()
    );
    expect(requests[kind]).toEqual(storedValues(kind));
    expect(Object.values(requests[kind])).not.toContain(undefined);
    expect(schema.safeParse(requests[kind]).success).toBe(true);
  });

  it("leaves out what the person cleared", () => {
    const request = toUpdateRequest.bolus({
      ...STORED_ENTRIES.bolus.record.data,
      duration: undefined,
      insulinType: "",
    });

    expect(request.duration).toBeUndefined();
    expect(request.insulinType).toBeUndefined();
    expect(request.insulin).toBe(2.5);
  });

  it("carries a snapshot that is linked to no insulin", () => {
    const unlinked = "00000000-0000-0000-0000-000000000000";
    const request = toUpdateRequest.bolus({
      ...STORED_ENTRIES.bolus.record.data,
      insulinContext: { patientInsulinId: unlinked, dia: 6, peak: 45 },
    });

    expect(UpdateBolusRequestSchema.parse(request).patientInsulinId).toBe(unlinked);
  });

  it("does not guess a value the record does not have", () => {
    const request = toUpdateRequest.bgCheck({ id: "1", mills: 0, glucose: 100 });

    expect(request).toMatchObject({ timestamp: "1970-01-01T00:00:00.000Z", glucose: 100 });
    expect(request.units).toBeUndefined();
    expect(request.glucoseType).toBeUndefined();
    expect(request.utcOffset).toBeUndefined();
    expect(request.app).toBeUndefined();
  });
});

describe("the fields a person left alone", () => {
  const opened = () => ({
    kind: "bolus" as const,
    data: { id: "b1", mills: 0, insulin: 5, duration: undefined, insulinType: "Fiasp" },
  });

  it.each(ENTRY_KINDS)("are all those of a %s that was only opened", (kind) => {
    expect(unchangedFields(requests[kind], STORED_ENTRIES[kind].record)).toEqual(
      Object.keys(requests[kind])
    );
  });

  it("are those that hold what the dialog showed first, also when that is nothing", () => {
    const record = opened();
    const request = toUpdateRequest.bolus({ ...record.data, mills: 60_000, insulinType: "" });

    const unchanged = unchangedFields(request, record);

    expect(unchanged).not.toContain("timestamp");
    expect(unchanged).not.toContain("insulinType");
    expect(unchanged).toEqual(expect.arrayContaining(["insulin", "duration", "device"]));
  });

  it("do not include one that was sent changed before, as that save can be stored", () => {
    const record = opened();
    noteSent(toUpdateRequest.bolus({ ...record.data, insulin: 6 }), record);

    const unchanged = unchangedFields(toUpdateRequest.bolus(record.data), record);

    expect(unchanged).not.toContain("insulin");
    expect(unchanged).toContain("timestamp");
    expect(unchangedFields(toUpdateRequest.bolus(record.data), opened())).toContain("insulin");
  });
});

it("counts a field as unchanged again when the save that sent it was refused", () => {
  const record = { kind: "bolus" as const, data: { id: "b2", mills: 0, insulin: 5 } };
  const forget = noteSent(toUpdateRequest.bolus({ ...record.data, insulin: 600 }), record);
  forget();

  expect(unchangedFields(toUpdateRequest.bolus(record.data), record)).toContain("insulin");
});

describe("the insulin of a stored bolus", () => {
  const curve = { dia: 6, peak: 45 };

  it.each([
    { type: "Fiasp", context: "Fiasp", typed: "Fiasp", keeps: true },
    { type: "Fiasp", context: "Fiasp", typed: " fiasp", keeps: true },
    { type: "NovoRapid", context: "Fiasp", typed: "FIASP", keeps: true },
    { type: undefined, context: "Fiasp", typed: undefined, keeps: true },
    { type: undefined, context: "Unknown", typed: "Humalog", keeps: true },
    { type: "Unknown", context: "Unknown", typed: "Humalog", keeps: true },
    { type: "Unknown", context: "", typed: "", keeps: true },
    { type: "Fiasp", context: "Fiasp", typed: "Humalog", keeps: false },
    { type: "Fiasp", context: "Fiasp", typed: "", keeps: false },
    { type: "Fiasp", context: "Unknown", typed: "", keeps: false },
    { type: "Fiasp", context: "Unknown", typed: "Humalog", keeps: false },
    { type: undefined, context: "Fiasp", typed: "Humalog", keeps: false },
  ])("stored as $type / $context stays with $typed typed: $keeps", (c) => {
    const stored = { insulinType: c.type, insulinContext: { ...curve, insulinName: c.context } };
    expect(keepsInsulin(stored, c.typed)).toBe(c.keeps);
  });
});
