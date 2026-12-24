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
    await rowOf("Bolus").getByText("3U").click();

    expect(onRowClick).toHaveBeenCalledExactlyOnceWith(bolus);
  });
});
