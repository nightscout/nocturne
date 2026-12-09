import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import {
  GlucoseDirection,
  GlucoseStatus,
  NotificationUrgency,
  PeopleColumn,
  PeopleSortColumn,
  PeopleSortDirection,
  TenantOverviewAttentionKind,
  type PeopleSort,
  type TenantOverviewItem,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import PeopleRoster, { FIRST_ROWS } from "./PeopleRoster.svelte";
import { makePerson, minutesAgo } from "./people-fixtures.js";
import { aClickReaches } from "./roster-clicks.js";

const noAccessTitle = "You do not have access to this person's alerts";

function flaggedPerson(slug: string): TenantOverviewItem {
  return makePerson({
    slug,
    status: GlucoseStatus.Low,
    attention: [
      {
        kind: TenantOverviewAttentionKind.GlucoseOutOfRange,
        level: NotificationUrgency.Urgent,
      },
    ],
  });
}

function crowd(count: number, flagged: string[] = []): TenantOverviewItem[] {
  return Array.from({ length: count }, (_, i) => {
    const slug = `person${i}`;
    return flagged.includes(slug) ? flaggedPerson(slug) : makePerson({ slug });
  });
}

function renderRoster(
  people: TenantOverviewItem[],
  props: {
    split?: boolean;
    flaggedFirst?: boolean;
    sort?: PeopleSort | null;
    onSort?: (sort: PeopleSort | null) => void;
    columns?: PeopleColumn[];
  } = {}
) {
  return render(PeopleRoster, { props: { people, ...props } });
}

function linkedNames() {
  return page
    .getByTestId("person-row")
    .elements()
    .map((link) => link.querySelector("p")?.textContent?.trim());
}

/** The table row of the person, which holds their name link and every cell. */
function rowOf(slug: string) {
  return page.elementLocator(document.querySelector(`[role="row"][data-row="${slug}"]`)!);
}

function personRows() {
  return Array.from(document.querySelectorAll<HTMLElement>('[role="row"][data-row]'));
}

beforeEach(async () => {
  await page.viewport(1100, 900);
});

describe("PeopleRoster order and sections", () => {
  it("renders people in the order given and never reorders", async () => {
    renderRoster([
      makePerson({ slug: "zoe", status: GlucoseStatus.InRange }),
      makePerson({ slug: "amy", status: GlucoseStatus.UrgentLow }),
      makePerson({ slug: "mia", status: GlucoseStatus.Stale }),
    ]);

    await expect.element(page.getByText("Zoe")).toBeVisible();
    expect(linkedNames()).toEqual(["Zoe", "Amy", "Mia"]);
  });

  it("splits Flagged from Other people on attention, keeping order, with counts", async () => {
    renderRoster(crowd(6, ["person1", "person4"]), { split: true });

    await expect
      .element(page.getByRole("heading", { name: /Flagged\s*2/ }))
      .toBeVisible();
    await expect
      .element(page.getByRole("heading", { name: /Other people\s*4/ }))
      .toBeVisible();
    expect(linkedNames()).toEqual([
      "Person1",
      "Person4",
      "Person0",
      "Person2",
      "Person3",
      "Person5",
    ]);
  });

  it("keeps the given order with no sections when it is not asked to split", async () => {
    renderRoster(crowd(6, ["person1", "person4"]));

    await expect.element(page.getByText("Person0")).toBeVisible();
    expect(page.getByRole("heading").elements()).toHaveLength(0);
    expect(linkedNames()).toEqual([
      "Person0",
      "Person1",
      "Person2",
      "Person3",
      "Person4",
      "Person5",
    ]);
  });

  it("renders no heading at all when nobody is flagged", async () => {
    renderRoster(crowd(6), { split: true });

    await expect.element(page.getByText("Person0")).toBeVisible();
    expect(page.getByRole("heading").elements()).toHaveLength(0);
  });

  it("renders no Other people section when everyone is flagged", async () => {
    renderRoster([flaggedPerson("amy"), flaggedPerson("bob")], { split: true });

    await expect
      .element(page.getByRole("heading", { name: /Flagged\s*2/ }))
      .toBeVisible();
    expect(page.getByRole("heading", { name: /Other people/ }).elements())
      .toHaveLength(0);
  });
});

function frame() {
  return new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
}

describe("PeopleRoster reveal", () => {
  it("never mounts fewer rows than before when a poll lands while the rows are still mounting", async () => {
    const people = crowd(200, ["person3", "person150"]);
    const screen = renderRoster(people, { split: true });
    const counts = [page.getByTestId("person-row").elements().length];
    expect(counts[0]).toBe(FIRST_ROWS);

    for (let poll = 0; counts.at(-1)! < people.length; poll++) {
      if (poll < 6) await screen.rerender({ people: structuredClone(people) });
      await frame();
      counts.push(page.getByTestId("person-row").elements().length);
    }

    expect(counts.slice(1).every((count, i) => count >= counts[i])).toBe(true);
    expect(counts.at(-1)).toBe(people.length);
  });

  it("mounts a step at a time the new people of an answer the same size as the last", async () => {
    const first = crowd(150);
    const screen = renderRoster(first);
    await expect.poll(() => page.getByTestId("person-row").elements().length, { timeout: 30_000 }).toBe(150);

    const second = Array.from({ length: 150 }, (_, i) => makePerson({ slug: `other${i}` }));
    await screen.rerender({ people: second });

    expect(page.getByTestId("person-row").elements().length).toBeLessThan(second.length);
    await expect.poll(() => page.getByTestId("person-row").elements().length, { timeout: 30_000 }).toBe(150);
  });
});

describe("PeopleRoster table", () => {
  it.each([1, 4, 5])("uses one table with column headings at %i people", async (count) => {
    renderRoster(crowd(count));

    await expect.element(page.getByRole("table")).toBeVisible();
    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    expect(page.getByRole("row").elements()).toHaveLength(count + 1);
  });

  it("names every column of the Now lens", async () => {
    renderRoster(crowd(5));

    for (const name of [
      "Person",
      "Glucose, mg/dL",
      "Last 3 hours",
      "Alerts",
      "IOB, insulin on board",
      "COB, carbs on board",
      "Reservoir",
      "Pump battery",
    ]) {
      await expect.element(page.getByRole("columnheader", { name, exact: true })).toBeVisible();
    }
    expect(page.getByRole("columnheader", { name: "Reading age" }).elements()).toHaveLength(0);
  });

  it("shows only the columns chosen, after the person, in the table's order", async () => {
    renderRoster(crowd(5), {
      columns: [PeopleColumn.Glucose, PeopleColumn.ReadingAge, PeopleColumn.Trackers],
    });

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    expect(
      page
        .getByRole("columnheader")
        .elements()
        .map((heading) => heading.textContent?.trim())
    ).toEqual(["Person", "Glucose, mg/dL", "Reading age", "Trackers"]);
    expect(rowOf("person0").getByRole("cell").elements()).toHaveLength(3);
    expect(rowOf("person0").getByTestId("pump-cell").elements()).toHaveLength(0);
  });

  it("sets the grid of the columns chosen on the table, the same for the headings and each row", async () => {
    renderRoster(crowd(5), { columns: [PeopleColumn.Glucose, PeopleColumn.Iob] });

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    const table = page.getByTestId("people-table").element() as HTMLElement;
    expect(table.style.getPropertyValue("--people-columns")).toBe("minmax(8rem,1fr) 9rem 4.5rem");
    const tracks = (el: Element) => getComputedStyle(el).gridTemplateColumns.split(" ").length;
    expect(tracks(page.getByTestId("people-column-labels").element())).toBe(3);
    expect(tracks(rowOf("person0").element())).toBe(3);
  });

  it("gives each person a row headed by their name", async () => {
    renderRoster(crowd(5));

    await expect
      .element(rowOf("person2").getByRole("rowheader"))
      .toHaveTextContent("Person2");
    expect(rowOf("person2").getByRole("cell").elements().length).toBeGreaterThanOrEqual(6);
  });

  it("states the glucose unit in the column label", async () => {
    renderRoster(crowd(5));

    await expect
      .element(page.getByTestId("people-column-labels"))
      .toHaveTextContent("Glucose, mg/dL");
  });
});

describe("PeopleRoster sorting", () => {
  const byGlucose = { column: PeopleSortColumn.Glucose, direction: PeopleSortDirection.Descending };

  it("shows plain column headings and no sort select without a sort handler", async () => {
    renderRoster(crowd(5));

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    expect(page.getByRole("columnheader").getByRole("button").elements()).toHaveLength(0);
    expect(page.getByTestId("people-sort").elements()).toHaveLength(0);
  });

  it("marks the sorted column and only that one with aria-sort", async () => {
    renderRoster(crowd(5), { sort: byGlucose, onSort: () => {} });

    const sorted = document.querySelectorAll("[role=columnheader][aria-sort]");
    expect(sorted).toHaveLength(1);
    expect(sorted[0].getAttribute("aria-sort")).toBe("descending");
    expect(sorted[0].textContent).toContain("Glucose");
  });

  it("asks for the column's sort when the viewer presses its heading", async () => {
    const onSort = vi.fn();
    renderRoster(crowd(5), { onSort });

    await page.getByRole("button", { name: "Reservoir" }).click();

    expect(onSort).toHaveBeenCalledWith({
      column: PeopleSortColumn.Reservoir,
      direction: PeopleSortDirection.Ascending,
    });
  });

  it("sorts insulin on board highest first from its heading", async () => {
    const onSort = vi.fn();
    renderRoster(crowd(5), { onSort });

    await page.getByRole("button", { name: "IOB, insulin on board" }).click();

    expect(onSort).toHaveBeenCalledWith({
      column: PeopleSortColumn.Iob,
      direction: PeopleSortDirection.Descending,
    });
  });

  it("names the API's own order by name in the select when a filter orders it so", async () => {
    await page.viewport(375, 900);
    renderRoster(crowd(5), { onSort: () => {}, flaggedFirst: false });

    await expect.element(page.getByTestId("people-sort")).toHaveTextContent("By name");
  });

  it("keeps the alerts lock above the row's link, so its title shows on hover", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", activeAlertCount: undefined });
    renderRoster(people);

    const lock = rowOf("person0").getByTitle(noAccessTitle);
    await expect.element(lock).toBeVisible();
    // Polled: a row is hit-tested as empty until it is first painted (ROW_ITEM).
    await expect
      .poll(() => aClickReaches(lock.element(), lock.element()))
      .toBe(true);
  });

  it("offers the sorts in a select in place of the headings on a narrow container", async () => {
    await page.viewport(375, 900);
    const onSort = vi.fn();
    renderRoster(crowd(5), { onSort });

    const select = page.getByTestId("people-sort");
    await expect.element(select).toBeVisible();
    await expect.element(select).toHaveTextContent("Flagged first, then by name");
    expect(page.getByTestId("people-column-labels").element()).not.toBeVisible();

    await select.click();
    await page.getByRole("option", { name: "Glucose, highest first" }).click();

    expect(onSort).toHaveBeenCalledWith(byGlucose);
  });

  it("names the sort in force in the narrow select", async () => {
    await page.viewport(375, 900);
    renderRoster(crowd(5), { sort: byGlucose, onSort: () => {} });

    await expect.element(page.getByTestId("people-sort")).toHaveTextContent("Glucose, highest first");
  });
});

describe("PeopleRoster sort menu", () => {
  const byGlucose = { column: PeopleSortColumn.Glucose, direction: PeopleSortDirection.Descending };
  const byGri = { column: PeopleSortColumn.Gri, direction: PeopleSortDirection.Descending };

  it("shows beside the headings at a wide container", async () => {
    await page.viewport(1100, 900);
    renderRoster(crowd(5), { onSort: () => {} });

    await expect.element(page.getByTestId("people-sort")).toBeVisible();
    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
  });

  it("stays in step with the headings through the three-step cycle", async () => {
    await page.viewport(1100, 900);
    let sort: PeopleSort | null = null;
    const onSort = (next: PeopleSort | null) => {
      sort = next;
      void view.rerender({ sort, onSort });
    };
    const view = renderRoster(crowd(5), { sort, onSort });
    const menu = page.getByTestId("people-sort");

    await page.getByRole("button", { name: "Reservoir" }).click();
    await expect.element(menu).toHaveTextContent("Reservoir, lowest first");

    await menu.click();
    await page.getByRole("option", { name: "Glucose, highest first" }).click();
    await expect.element(menu).toHaveTextContent("Glucose, highest first");
    expect(sort).toEqual(byGlucose);
    expect(document.querySelectorAll("[role=columnheader][aria-sort]")).toHaveLength(1);

    await menu.click();
    await page.getByRole("option", { name: "Flagged first, then by name" }).click();
    expect(sort).toBeNull();
    expect(document.querySelectorAll("[role=columnheader][aria-sort]")).toHaveLength(0);
  });

  it("shows a saved view's sort that the lens does not list as the chosen item", async () => {
    await page.viewport(1100, 900);
    renderRoster(crowd(5), { sort: byGri, onSort: () => {} });

    const menu = page.getByTestId("people-sort");
    await expect.element(menu).toHaveTextContent("Glycemia Risk Index, highest first");
    await menu.click();
    await expect
      .element(page.getByRole("option", { name: "Glycemia Risk Index, highest first" }))
      .toHaveAttribute("aria-selected", "true");
  });

  it("offers only the sorts of the lens shown", async () => {
    await page.viewport(1100, 900);
    renderRoster(crowd(5), { onSort: () => {} });

    await page.getByTestId("people-sort").click();
    await expect.element(page.getByRole("option", { name: "Glucose, lowest first" })).toBeVisible();
    expect(page.getByRole("option", { name: "Glycemia Risk Index, highest first" }).elements()).toHaveLength(0);
  });
});

describe("a person's row", () => {
  const row = () => rowOf("person0");

  function renderOne(overrides: Partial<TenantOverviewItem>) {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", ...overrides });
    return renderRoster(people);
  }

  it("shows value, trend with its label and delta for a current reading, and no age", async () => {
    renderOne({});

    await expect
      .element(row().getByText("120", { exact: true }))
      .toBeVisible();
    await expect
      .element(row().getByRole("img", { name: "stable" }))
      .toBeVisible();
    await expect.element(row().getByTestId("bg-delta")).toHaveTextContent("+4");
    expect(row().getByTestId("reading-age").elements()).toHaveLength(0);
  });

  it("states the age of a reading that is not current beside its value", async () => {
    renderOne({ status: GlucoseStatus.Stale, lastReadingAt: minutesAgo(32) });

    await expect.element(row().getByTestId("reading-age")).toHaveTextContent(/32\s*m/);
  });

  it("states the age once, in its own column, when that column is shown", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", status: GlucoseStatus.Stale, lastReadingAt: minutesAgo(32) });
    renderRoster(people, { columns: [PeopleColumn.Glucose, PeopleColumn.ReadingAge] });

    await expect.element(row().getByTestId("reading-age")).toHaveTextContent(/32\s*m/);
    expect(row().getByTestId("reading-age").elements()).toHaveLength(1);
    await expect.element(rowOf("person1").getByTestId("reading-age")).toHaveTextContent(/5\s*m/);
  });

  it("drops the range colour and shows the history icon for a stale reading", async () => {
    renderOne({
      status: GlucoseStatus.Stale,
      lastReadingAt: minutesAgo(32),
    });

    const tile = row().getByText("120", { exact: true });
    await expect.element(tile).toBeVisible();
    expect(tile.element().className).toMatch(/bg-muted/);
    expect(tile.element().className).not.toMatch(/bg-glucose-/);
    await expect
      .element(row().getByTestId("age-history-icon"))
      .toBeInTheDocument();
  });

  it("states a stale reading by value and age only, with no arrow and no delta", async () => {
    renderOne({
      status: GlucoseStatus.Stale,
      lastReadingAt: minutesAgo(180),
    });

    await expect.element(row().getByText("120", { exact: true })).toBeVisible();
    expect(row().getByRole("img", { name: "stable" }).elements()).toHaveLength(0);
    expect(row().getByTestId("bg-delta").elements()).toHaveLength(0);
  });

  it("uses a neutral colour for a count with no active-alert reason", async () => {
    renderOne({ activeAlertCount: 2 });

    const mark = row().getByTestId("alert-badge").getByTestId("alert-mark");
    await expect.element(mark).toBeVisible();
    expect(mark.element().getAttribute("class")).not.toMatch(/severity/);
  });

  it("colours the tile from the server status for a current reading", async () => {
    renderOne({ status: GlucoseStatus.Low });

    const tile = row().getByText("120", { exact: true });
    await expect.element(tile).toBeVisible();
    expect(tile.element().className).toMatch(/bg-glucose-low/);
    expect(row().getByTestId("age-history-icon").elements()).toHaveLength(0);
  });

  it("shows a dash with no arrow and no delta when there is no reading", async () => {
    renderOne({
      latest: undefined,
      lastReadingAt: undefined,
      status: GlucoseStatus.Unknown,
      recentReadings: [],
    });

    await expect.element(row().getByText("—")).toBeVisible();
    expect(row().getByRole("img", { name: "stable" }).elements()).toHaveLength(0);
    expect(row().getByTestId("bg-delta").elements()).toHaveLength(0);
    await expect
      .element(row().getByTestId("age-history-icon"))
      .toBeInTheDocument();
  });

  it("labels a reading with no trend as unknown, never stable", async () => {
    renderOne({
      latest: { mgdl: 120, delta: 1, direction: GlucoseDirection.None },
    });

    await expect
      .element(row().getByRole("img", { name: "unknown" }))
      .toBeVisible();
    expect(row().getByRole("img", { name: "stable" }).elements()).toHaveLength(0);
  });

  it("shows a lock and no badge when the alert count is null", async () => {
    renderOne({ activeAlertCount: undefined });

    await expect.element(row().getByTitle(noAccessTitle)).toBeVisible();
    expect(row().getByTestId("alert-badge").elements()).toHaveLength(0);
  });

  it("shows the count in the severity colour and no lock when alerts are active", async () => {
    renderOne({
      activeAlertCount: 3,
      attention: [
        {
          kind: TenantOverviewAttentionKind.ActiveAlert,
          level: NotificationUrgency.Hazard,
        },
      ],
    });

    const badge = row().getByTestId("alert-badge");
    await expect.element(badge).toHaveTextContent("3");
    await expect.element(badge.getByTestId("alert-mark")).toHaveClass(/text-severity-hazard/);
    expect(row().getByTitle(noAccessTitle).elements()).toHaveLength(0);
  });

  it("shows neither badge nor lock when there are no active alerts", async () => {
    renderOne({ activeAlertCount: 0 });

    await expect.element(row().getByText("Person0")).toBeVisible();
    expect(row().getByTestId("alert-badge").elements()).toHaveLength(0);
    expect(row().getByTitle(noAccessTitle).elements()).toHaveLength(0);
  });

  it("draws the 3-hour trace only when there are readings", async () => {
    renderOne({});
    await expect.element(row().getByTestId("person-trace")).toBeInTheDocument();
  });

  it("draws no trace without readings", async () => {
    renderOne({ recentReadings: [] });

    await expect.element(row().getByText("Person0")).toBeVisible();
    expect(row().getByTestId("person-trace").elements()).toHaveLength(0);
  });
});

describe("PeopleRoster insulin and carbs on board", () => {
  it("shows insulin and carbs on board in cells of their own", async () => {
    renderRoster(crowd(5));

    await expect.element(rowOf("person0").getByTestId("iob-cell")).toHaveTextContent(/1\.50?\s*U/);
    await expect.element(rowOf("person0").getByTestId("cob-cell")).toHaveTextContent("20 g");
  });

  it("leaves a figure the API does not know empty, with no zero", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", therapy: { iob: 0, iobKnown: false, cob: 0, cobKnown: false } });
    people[1] = makePerson({ slug: "person1", therapy: undefined });
    renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("iob-cell")).toBeInTheDocument();
    for (const slug of ["person0", "person1"]) {
      expect(rowOf(slug).getByTestId("iob-cell").element().textContent?.trim()).toBe("");
      expect(rowOf(slug).getByTestId("cob-cell").element().textContent?.trim()).toBe("");
    }
  });

  it("dims a figure beside a reading that is not current", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", status: GlucoseStatus.Stale, lastReadingAt: minutesAgo(120) });
    renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("iob-cell")).toHaveClass(/opacity-60/);
    await expect.element(rowOf("person0").getByTestId("cob-cell")).toHaveClass(/opacity-60/);
    expect(rowOf("person1").getByTestId("iob-cell").element().className).not.toMatch(/opacity-60/);
  });

  it("says so when the viewer has no access to a person's treatments", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", therapy: undefined });
    renderRoster(people);

    await expect
      .element(rowOf("person0").getByTestId("iob-cell").getByTitle("You do not have access to this person's treatments"))
      .toBeVisible();
  });

  it("labels each figure below the wide layout, where no heading names it", async () => {
    await page.viewport(375, 900);
    renderRoster(crowd(5));

    await expect.element(rowOf("person0").getByTestId("iob-cell")).toHaveTextContent(/IOB\s*1\.50?\s*U/);
    await expect.element(rowOf("person0").getByTestId("cob-cell")).toHaveTextContent(/COB\s*20 g/);
  });
});

describe("PeopleRoster with the alerts column off", () => {
  it("keeps a person's active alerts beside their name", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", activeAlertCount: 2 });
    renderRoster(people, { columns: [PeopleColumn.Glucose] });

    await expect.element(rowOf("person0").getByRole("rowheader").getByTestId("alert-badge")).toBeVisible();
    expect(rowOf("person1").getByTestId("alert-badge").elements()).toHaveLength(0);
  });

  it("keeps the lock of a person whose alerts the viewer cannot read beside their name", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", activeAlertCount: undefined });
    renderRoster(people, { columns: [PeopleColumn.Glucose] });

    await expect.element(rowOf("person0").getByRole("rowheader").getByTitle(noAccessTitle)).toBeVisible();
    expect(rowOf("person1").getByTitle(noAccessTitle).elements()).toHaveLength(0);
  });
});

describe("PeopleRoster trackers", () => {
  it("lists each active tracker by name with its age, or the time to its event", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      trackers: [
        { id: "t1", name: "Sensor", ageHours: 50, urgency: NotificationUrgency.Info },
        { id: "t2", name: "Clinic visit", hoursUntilEvent: 30, urgency: NotificationUrgency.Warn },
      ],
    });
    people[1] = makePerson({ slug: "person1", trackers: [] });
    renderRoster(people, { columns: [PeopleColumn.Glucose, PeopleColumn.Trackers] });

    const cell = rowOf("person0").getByTestId("trackers-cell");
    await expect.element(cell).toHaveTextContent(/Sensor\s*2d 2h/);
    await expect.element(cell).toHaveTextContent(/Warning:\s*Clinic visit\s*in 1d 6h/);
    expect(rowOf("person1").getByTestId("trackers-cell").element().textContent?.trim()).toBe("");
  });

  it("says so when the viewer has no access to a person's trackers", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", trackers: undefined });
    renderRoster(people, { columns: [PeopleColumn.Glucose, PeopleColumn.Trackers] });

    await expect
      .element(rowOf("person0").getByTitle("You do not have access to this person's trackers"))
      .toBeVisible();
  });
});

describe("PeopleRoster pump values", () => {
  it("shows the reservoir and the pump battery in cells of their own", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      devices: { reservoirUnits: 120, pumpBatteryPercent: 80 },
    });
    renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("pump-cell")).toHaveTextContent("120 U");
    await expect.element(rowOf("person0").getByTestId("pump-battery-cell")).toHaveTextContent("80%");
    expect(rowOf("person0").getByTestId("pump-cell").element().textContent).not.toContain("%");
  });

  it("leaves the pump cells empty, with no zero, when devices is null", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", devices: undefined });
    renderRoster(people);

    const cell = rowOf("person0").getByTestId("pump-cell");
    await expect.element(cell).toBeInTheDocument();
    expect(cell.element().textContent?.trim()).toBe("");
    expect(rowOf("person0").getByTestId("pump-battery-cell").element().textContent?.trim()).toBe("");
  });

  it("shows the age of the pump snapshot with each pump value", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      devices: {
        reservoirUnits: 120,
        pumpBatteryPercent: 85,
        snapshotAt: minutesAgo(120),
      },
    });
    renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("pump-cell")).toHaveTextContent(/120 U\s*2\s*h/);
    await expect.element(rowOf("person0").getByTestId("pump-battery-cell")).toHaveTextContent(/85%\s*2\s*h/);
  });

  it("shows the age beside a battery reading that has no reservoir", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      devices: { pumpBatteryPercent: 40, snapshotAt: minutesAgo(120) },
    });
    renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("pump-battery-cell")).toHaveTextContent(/40%\s*2\s*h/);
    expect(rowOf("person0").getByTestId("pump-cell").element().textContent?.trim()).toBe("");
  });

  it("shows no pump age without a snapshot time", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      devices: { reservoirUnits: 120, pumpBatteryPercent: 85 },
    });
    renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("pump-cell")).toBeInTheDocument();
    expect(page.getByTestId("pump-age").elements()).toHaveLength(0);
  });
});

describe("PeopleRoster reasons", () => {
  it("shows a flagged person's reasons under the name and none for others", async () => {
    renderRoster(crowd(5, ["person1"]));

    await expect.element(page.getByText("Low, steady")).toBeVisible();
    expect(page.getByTestId("attention-reasons").elements()).toHaveLength(1);
  });
});

describe("PeopleRoster in mmol/L", () => {
  beforeEach(() => {
    glucoseUnits.current = "mmol";
  });
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it("follows the unit setting in the column label, tile value and delta", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      latest: { mgdl: 99, delta: 18, direction: GlucoseDirection.Flat },
    });
    renderRoster(people);

    await expect
      .element(page.getByTestId("people-column-labels"))
      .toHaveTextContent("Glucose, mmol/L");
    const row = rowOf("person0");
    await expect.element(row.getByText("5.5", { exact: true })).toBeVisible();
    await expect.element(row.getByTestId("bg-delta")).toHaveTextContent("+1.0");
    await expect.element(row.getByTestId("bg-delta")).toHaveTextContent("mmol/L");
  });
});

describe("PeopleRoster on a narrow container", () => {
  afterEach(async () => {
    await page.viewport(1100, 900);
  });

  it.each([320, 375, 768])("fits every row without overflow or a clipped name at %ipx", async (width) => {
    await page.viewport(width, 900);
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      displayName: "Alexandria Montgomery",
      activeAlertCount: 3,
    });
    people[1] = makePerson({
      slug: "person1",
      latest: undefined,
      lastReadingAt: undefined,
      status: GlucoseStatus.Unknown,
      recentReadings: [],
    });
    renderRoster(people);

    await expect.element(page.getByTestId("person-row").first()).toBeVisible();
    for (const row of personRows()) {
      expect(row.scrollWidth).toBeLessThanOrEqual(row.clientWidth);
      const name = row.querySelector("p")!;
      expect(name.scrollWidth).toBeLessThanOrEqual(name.clientWidth);
    }
    for (const age of page.getByTestId("reading-age").elements()) {
      expect(age.scrollWidth).toBeLessThanOrEqual(age.clientWidth);
    }
  });

  it("hides the column labels and shows the unit beside the value below the wide layout", async () => {
    await page.viewport(375, 900);
    renderRoster(crowd(5));

    await expect.element(page.getByTestId("person-row").first()).toBeVisible();
    expect(page.getByTestId("people-column-labels").element()).not.toBeVisible();
    await expect
      .element(rowOf("person0").getByText("mg/dL").first())
      .toBeVisible();
  });
});

describe("PeopleRoster row density", () => {
  it("keeps a row with no reasons, a trace and pump cells to 48px", async () => {
    renderRoster(crowd(5));

    await expect.element(rowOf("person0").getByTestId("person-trace")).toBeInTheDocument();
    await expect.element(rowOf("person0").getByTestId("pump-cell")).toBeVisible();
    // A row skips layout until it is first painted (ROW_ITEM), and holds a placeholder height until then.
    await expect
      .poll(() => Math.max(...personRows().map((row) => row.getBoundingClientRect().height)))
      .toBeLessThanOrEqual(48);
  });
});
