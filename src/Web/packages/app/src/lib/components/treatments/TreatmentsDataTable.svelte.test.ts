import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { BolusType, GlucoseUnit } from "#lib/api/index.js";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import TreatmentsDataTable from "./TreatmentsDataTable.svelte";

const mills = Date.UTC(2026, 2, 1, 8, 30);
const automatic: EntryRecord = {
  kind: "bolus",
  data: { id: "b1", mills, insulin: 2.5, programmed: 5, automatic: true, dataSource: "glooko" },
};
const manual: EntryRecord = {
  kind: "bolus",
  data: {
    id: "b2",
    mills: mills - 60_000,
    insulin: 4,
    programmed: 5,
    bolusType: BolusType.Normal,
    dataSource: "manual",
  },
};
const carbs: EntryRecord = {
  kind: "carbs",
  data: { id: "c1", mills: mills - 120_000, carbs: 45, dataSource: "glooko" },
};
const bgCheck: EntryRecord = {
  kind: "bgCheck",
  data: { id: "g1", mills: mills - 180_000, glucose: 5.5, units: GlucoseUnit.Mmol, mgdl: 99 },
};
const rows = [automatic, manual, carbs, bgCheck];
const row = (index: number) => page.getByTestId("treatment-row").nth(index);

describe("TreatmentsDataTable", () => {
  beforeEach(() => {
    glucoseUnits.current = "mmol";
  });
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it("shows the insulin given, the carbs, and the glucose in the unit of the reader", async () => {
    await render(TreatmentsDataTable, { rows });

    const value = (index: number, text: string | RegExp) =>
      row(index).getByRole("cell", { name: text, exact: true });
    await expect.element(value(0, /^2\.50?U$/)).toBeVisible();
    await expect.element(value(1, /^4(\.0+)?U$/)).toBeVisible();
    await expect.element(value(2, "45g")).toBeVisible();
    await expect.element(value(3, "5.5 mmol/L")).toBeVisible();
  });

  it("marks only the bolus that a system gave as automatic", async () => {
    await render(TreatmentsDataTable, { rows });

    await expect.element(row(0).getByRole("cell", { name: "Auto", exact: true })).toBeVisible();
    await expect.element(row(1).getByRole("cell", { name: "Normal", exact: true })).toBeVisible();
  });

  it("deletes the selected rows only", async () => {
    const onBulkDelete = vi.fn();
    await render(TreatmentsDataTable, { rows, onBulkDelete });

    await row(1).getByRole("checkbox").click();
    await row(2).getByRole("checkbox").click();
    await expect.element(page.getByText("2 records selected")).toBeVisible();
    await page.getByRole("button", { name: "Delete selected" }).click();

    expect(onBulkDelete.mock.calls).toEqual([[[manual, carbs]]]);
  });

  it("leaves the rows of the source that was chosen", async () => {
    await render(TreatmentsDataTable, { rows });

    await page.getByRole("button", { name: "Source" }).click();
    await page.getByRole("option", { name: "glooko" }).click();

    await expect.element(row(2)).not.toBeInTheDocument();
    await expect.element(row(0)).toMatchTextContent(/2\.50?U/);
    await expect.element(row(1)).toMatchTextContent("45g");
  });
});
