import { expect, it } from "vitest";
import { STORED_ENTRIES } from "#lib/components/entries/stored-entry-fixtures.js";
import { toCreateEntryInput, toUpdateEntryInput } from "./entry-request";

it("keeps the app that stored a record on an edit, and names itself on a new one", () => {
  const { record } = STORED_ENTRIES.carbs;

  expect(toUpdateEntryInput(record)).toMatchObject({
    kind: "carbs",
    id: record.data.id,
    data: { app: "Loop", device: "pump-1", fatGrams: 12, proteinGrams: 20 },
  });
  expect(toCreateEntryInput(record).data.app).toBe("Nocturne Web");
});
