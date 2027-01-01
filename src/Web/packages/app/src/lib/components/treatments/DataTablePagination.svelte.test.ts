import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { expect, it, vi } from "vitest";
import type { Table } from "@tanstack/table-core";
import DataTablePagination from "./DataTablePagination.svelte";

it("names the button for each page it goes to", async () => {
  const went: string[] = [];
  const table = {
    getState: () => ({ pagination: { pageIndex: 2, pageSize: 25 } }),
    getPageCount: () => 9,
    getCanPreviousPage: () => true,
    getCanNextPage: () => true,
    setPageSize: vi.fn(),
    setPageIndex: (index: number) => went.push(`page ${index}`),
    previousPage: () => went.push("previous"),
    nextPage: () => went.push("next"),
  } as unknown as Table<unknown>;
  await render(DataTablePagination, { table, selectedCount: 0, totalCount: 200 });

  for (const name of ["First page", "Previous page", "Next page", "Last page"])
    await page.getByRole("button", { name, exact: true }).click();

  expect(went).toEqual(["page 0", "previous", "next", "page 8"]);
});
