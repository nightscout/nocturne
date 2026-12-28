import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import {
  PeopleColumn,
  PeopleSortColumn,
  PeopleSortDirection,
  type PeopleSort,
  type TenantReviewThresholds,
} from "@nocturne/api-client";
import PeopleSortMenu from "./PeopleSortMenu.svelte";
import { DEFAULT_COLUMNS } from "./people-columns.js";

const ascending = (column: PeopleSortColumn): PeopleSort => ({
  column,
  direction: PeopleSortDirection.Ascending,
});
const descending = (column: PeopleSortColumn): PeopleSort => ({
  column,
  direction: PeopleSortDirection.Descending,
});

async function renderMenu(
  props: {
    sort?: PeopleSort | null;
    onSort?: (sort: PeopleSort | null) => void;
    columns?: readonly PeopleColumn[];
    flaggedFirst?: boolean;
    thresholds?: TenantReviewThresholds;
  } = {}
) {
  return render(PeopleSortMenu, {
    props: {
      sort: null,
      onSort: () => {},
      columns: DEFAULT_COLUMNS.now,
      flaggedFirst: true,
      ...props,
    },
  });
}

const menu = () => page.getByTestId("people-sort");

async function optionNames() {
  await menu().click();
  await expect.element(page.getByRole("option").first()).toBeVisible();
  return page
    .getByRole("option")
    .elements()
    .map((option) => option.textContent?.replace(/\s+/g, " ").trim());
}

describe("PeopleSortMenu", () => {
  it("offers the name and each column's sort in both directions, the heading's first press first", async () => {
    await renderMenu({
      columns: [PeopleColumn.Iob, PeopleColumn.RecentGlucose, PeopleColumn.Reservoir],
    });

    expect(await optionNames()).toEqual([
      "Flagged first, then by name",
      "Name, A to Z",
      "Name, Z to A",
      "IOB, highest first",
      "IOB, lowest first",
      "Reservoir, lowest first",
      "Reservoir, highest first",
    ]);
  });

  it("offers GMI and CV in Review, and names the bands by the review's edges", async () => {
    await renderMenu({ columns: DEFAULT_COLUMNS.review, thresholds: { low: 70, veryLow: 54 } });

    const names = await optionNames();
    for (const name of [
      "GMI, lowest first",
      "GMI, highest first",
      "CV, lowest first",
      "CV, highest first",
      "Below 70, highest first",
      "Below 54, lowest first",
    ]) {
      expect(names).toContain(name);
    }
    expect(names).not.toContain("Glucose, lowest first");
  });

  it("names the API's own order by name when a filter orders it so", async () => {
    await renderMenu({ flaggedFirst: false });

    await expect.element(menu()).toMatchTextContent("By name");
  });

  it("asks for the sort chosen, and for none", async () => {
    const onSort = vi.fn();
    await renderMenu({ sort: descending(PeopleSortColumn.Glucose), onSort });

    await menu().click();
    await page.getByRole("option", { name: "Pump battery, highest first" }).click();
    expect(onSort).toHaveBeenLastCalledWith(descending(PeopleSortColumn.PumpBattery));

    await menu().click();
    await page.getByRole("option", { name: "Flagged first, then by name" }).click();
    expect(onSort).toHaveBeenLastCalledWith(null);
  });

  it("shows a sort the headings reach as the chosen item", async () => {
    await renderMenu({ sort: ascending(PeopleSortColumn.Glucose) });

    await expect.element(menu()).toMatchTextContent("Glucose, lowest first");
    await menu().click();
    await expect
      .element(page.getByRole("option", { name: "Glucose, lowest first" }))
      .toHaveAttribute("aria-selected", "true");
  });

  it("lists a sort the headings do not reach and shows it as the chosen item", async () => {
    await renderMenu({ sort: descending(PeopleSortColumn.ReadingAge) });

    await expect.element(menu()).toMatchTextContent("Reading age, highest first");
    const names = await optionNames();
    expect(names).toContain("Reading age, highest first");
    expect(names).not.toContain("Reading age, lowest first");
    await expect
      .element(page.getByRole("option", { name: "Reading age, highest first" }))
      .toHaveAttribute("aria-selected", "true");
  });
});
