import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";

import AuditMutationsTable from "./AuditMutationsTable.svelte";

describe("AuditMutationsTable", () => {
  it("names a change that a data source made, with the number of records and the source", async () => {
    render(AuditMutationsTable, {
      rows: [
        {
          id: "0198c0de-0000-7000-8000-000000000001",
          entityType: "Bolus",
          action: "source_change",
          changes: JSON.stringify({ count: 3, scope: "data_source=glooko-connector" }),
          createdAt: "2026-07-10T12:00:00Z",
        },
      ],
      globalFilter: "",
    });

    await page.getByText("Changed by the source").click();

    await expect.element(page.getByText("Records changed:")).toBeVisible();
    await expect.element(page.getByText("data_source=glooko-connector")).toBeVisible();
    await expect.element(page.getByText("3", { exact: true })).toBeVisible();
  });
});
