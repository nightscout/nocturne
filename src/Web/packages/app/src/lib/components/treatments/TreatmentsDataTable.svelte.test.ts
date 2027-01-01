import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { BolusType, GlucoseUnit } from "#lib/api/index.js";
import type { EntryRecord, LogRecord } from "#lib/constants/entry-categories.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { formatDateTimeCompact } from "#lib/utils/formatting.js";
import TreatmentsDataTable from "./TreatmentsDataTable.svelte";

const start = Date.UTC(2026, 0, 5, 9, 0);
const end = Date.UTC(2026, 0, 5, 11, 0);

const bolus: LogRecord = { kind: "bolus", data: { id: "bolus-1", insulin: 3, mills: start } };
const override: LogRecord = {
  kind: "override",
  data: {
    id: "override-1",
    state: "Custom",
    givenName: "Jogging",
    startMills: start,
    source: "Loop",
  },
};
const target: LogRecord = {
  kind: "temporaryTarget",
  data: { id: "target-1", state: "Active", startMills: start, endMills: end, source: "aaps" },
};

const rowOf = (text: string) => page.getByTestId("treatment-row").filter({ hasText: text });

describe("TreatmentsDataTable", () => {
  it("shows the name, the end and the source of an override and a temporary target", async () => {
    await render(TreatmentsDataTable, { rows: [override, target] });

    const shown = rowOf("Jogging");
    await expect.element(shown).toMatchTextContent("Override");
    await expect.element(shown).toMatchTextContent("No end");
    await expect.element(shown).toMatchTextContent("Loop");
    await expect
      .element(shown)
      .toMatchTextContent(formatDateTimeCompact(new Date(start).toISOString()));
    await expect
      .element(rowOf("Temporary target"))
      .toMatchTextContent(`Until ${formatDateTimeCompact(new Date(end).toISOString())}`);
  });

  it.each([
    [0.05, "0.05U"],
    [0.25, "0.25U"],
    [1.25, "1.25U"],
    [0.04, "0.04U"],
    [2.03, "2.03U"],
  ])("shows %s units with two decimals", async (units, text) => {
    const injection: LogRecord = {
      kind: "basalInjection",
      data: { id: "injection-1", units, mills: start },
    };
    await render(TreatmentsDataTable, {
      rows: [{ kind: "bolus", data: { id: "bolus-1", insulin: units, mills: start } }, injection],
    });

    await expect
      .element(rowOf("Bolus").getByRole("cell", { name: text, exact: true }))
      .toBeVisible();
    await expect
      .element(rowOf("Long-acting injection").getByRole("cell", { name: text, exact: true }))
      .toBeVisible();
  });

  it("hands an override to the delete", async () => {
    const onDelete = vi.fn();
    await render(TreatmentsDataTable, { rows: [bolus, override], onDelete });

    await rowOf("Jogging").getByRole("button", { name: "Delete" }).click();

    expect(onDelete).toHaveBeenCalledExactlyOnceWith(override);
  });

  it("opens an entry from its row, and not an override", async () => {
    const onRowClick = vi.fn();
    await render(TreatmentsDataTable, { rows: [bolus, override], onRowClick });

    await rowOf("Jogging").getByText("Jogging").click();
    await rowOf("Bolus").getByText("3.00U").click();

    expect(onRowClick).toHaveBeenCalledExactlyOnceWith(bolus);
  });

  describe("with a selected bolus and carb entry", () => {
    const carbs: LogRecord = { kind: "carbs", data: { id: "carbs-1", carbs: 45, mills: start } };
    const unselected: LogRecord = {
      kind: "carbs",
      data: { id: "carbs-2", carbs: 12, mills: start },
    };
    const deleteSelected = page.getByRole("button", { name: "Delete selected" });

    async function selectBoth() {
      const onBulkDelete = vi.fn();
      await render(TreatmentsDataTable, { rows: [bolus, carbs, unselected], onBulkDelete });
      await rowOf("3.00U").getByRole("checkbox").click();
      await rowOf("45g").getByRole("checkbox").click();
      await expect.element(page.getByText("2 records selected")).toBeVisible();
      return onBulkDelete;
    }

    it.each([
      {
        filter: "search",
        apply: () => page.getByPlaceholder("Search records...").fill("carb"),
      },
      {
        filter: "type",
        apply: async () => {
          await page.getByRole("button", { name: "Type" }).click();
          await page.getByRole("option", { name: "Carb" }).click();
        },
      },
    ])("counts and deletes only the rows the $filter filter shows", async ({ apply }) => {
      const onBulkDelete = await selectBoth();

      await apply();

      await expect.element(page.getByText("1 record selected")).toBeVisible();
      await expect.element(page.getByText("1 of 2 row(s) selected")).toBeVisible();
      await deleteSelected.click();
      expect(onBulkDelete.mock.calls).toEqual([[[carbs]]]);
    });

    it("offers no delete while the filter hides them all, and both again without the filter", async () => {
      const onBulkDelete = await selectBoth();
      const search = page.getByPlaceholder("Search records...");

      await search.fill("nothing has this");
      await expect.element(deleteSelected).not.toBeInTheDocument();

      await search.fill("");
      await deleteSelected.click();
      expect(onBulkDelete.mock.calls).toEqual([[[bolus, carbs]]]);
    });
  });
});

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
  data: { id: "c1", mills: mills - 120_000, carbs: 12.5, dataSource: "glooko" },
};
const bgCheck: EntryRecord = {
  kind: "bgCheck",
  data: { id: "g1", mills: mills - 180_000, glucose: 5.5, units: GlucoseUnit.Mmol, mgdl: 99 },
};
const rows = [automatic, manual, carbs, bgCheck];
const row = (index: number) => page.getByTestId("treatment-row").nth(index);

describe("TreatmentsDataTable entries", () => {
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
    await expect.element(value(2, "12.5g")).toBeVisible();
    await expect.element(value(3, "5.5 mmol/L")).toBeVisible();
  });

  it("shows no number for a BG check without a value", async () => {
    await render(TreatmentsDataTable, {
      rows: [{ kind: "bgCheck", data: { id: "g0", mills, glucose: 0, mgdl: 0 } }],
    });

    await expect.element(row(0)).toMatchTextContent("\u2014");
    await expect.element(row(0)).not.toMatchTextContent(/\d\s*mmol/);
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
    await expect.element(row(1)).toMatchTextContent("12.5g");
  });
});
