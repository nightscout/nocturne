import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import type { LogRecord } from "#lib/constants/entry-categories.js";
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
