import { describe, expect, it } from "vitest";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { STORED_ENTRIES } from "#lib/components/entries/stored-entry-fixtures.js";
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

it("keeps the app that stored a record on an edit, and names itself on a new one", () => {
  const { record } = STORED_ENTRIES.carbs;

  expect(toUpdateEntryInput(record)).toMatchObject({
    kind: "carbs",
    id: record.data.id,
    data: { app: "Loop", device: "pump-1", fatGrams: 12, proteinGrams: 20 },
  });
  expect(toCreateEntryInput(record).data.app).toBe("Nocturne Web");
});
