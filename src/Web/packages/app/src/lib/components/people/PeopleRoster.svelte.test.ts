import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import {
  GlucoseDirection,
  GlucoseStatus,
  SensorRangeSide,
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
import { readServerClock } from "#lib/stores/server-clock.svelte.js";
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

async function renderRoster(
  people: TenantOverviewItem[],
  props: {
    split?: boolean;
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
    await renderRoster([
      makePerson({ slug: "zoe", status: GlucoseStatus.InRange }),
      makePerson({ slug: "amy", status: GlucoseStatus.UrgentLow }),
      makePerson({ slug: "mia", status: GlucoseStatus.Stale }),
    ]);

    await expect.element(page.getByText("Zoe")).toBeVisible();
    expect(linkedNames()).toEqual(["Zoe", "Amy", "Mia"]);
  });

  it("splits Flagged from Other people on attention, keeping order, with counts", async () => {
    await renderRoster(crowd(6, ["person1", "person4"]), { split: true });

    await expect.element(page.getByRole("heading", { name: /Flagged\s*2/ })).toBeVisible();
    await expect.element(page.getByRole("heading", { name: /Other people\s*4/ })).toBeVisible();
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
    await renderRoster(crowd(6, ["person1", "person4"]));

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
    await renderRoster(crowd(6), { split: true });

    await expect.element(page.getByText("Person0")).toBeVisible();
    expect(page.getByRole("heading").elements()).toHaveLength(0);
  });

  it("renders no Other people section when everyone is flagged", async () => {
    await renderRoster([flaggedPerson("amy"), flaggedPerson("bob")], { split: true });

    await expect.element(page.getByRole("heading", { name: /Flagged\s*2/ })).toBeVisible();
    expect(page.getByRole("heading", { name: /Other people/ }).elements()).toHaveLength(0);
  });
});

function frame() {
  return new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
}

describe("PeopleRoster reveal", () => {
  it("never mounts fewer rows than before when a poll lands while the rows are still mounting", async () => {
    const people = crowd(200, ["person3", "person150"]);
    const screen = await renderRoster(people, { split: true });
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
    const screen = await renderRoster(first);
    await expect
      .poll(() => page.getByTestId("person-row").elements().length, { timeout: 30_000 })
      .toBe(150);

    const second = Array.from({ length: 150 }, (_, i) => makePerson({ slug: `other${i}` }));
    await screen.rerender({ people: second });

    expect(page.getByTestId("person-row").elements().length).toBeLessThan(second.length);
    await expect
      .poll(() => page.getByTestId("person-row").elements().length, { timeout: 30_000 })
      .toBe(150);
  });
});

describe("PeopleRoster table", () => {
  it.each([1, 4, 5])("uses one table with column headings at %i people", async (count) => {
    await renderRoster(crowd(count));

    await expect.element(page.getByRole("table")).toBeVisible();
    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    expect(page.getByRole("row").elements()).toHaveLength(count + 1);
  });

  it("names every column of the Now lens", async () => {
    await renderRoster(crowd(5));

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
    await renderRoster(crowd(5), {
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
    await renderRoster(crowd(5), { columns: [PeopleColumn.Glucose, PeopleColumn.Iob] });

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    const table = page.getByTestId("people-table").element() as HTMLElement;
    expect(table.style.getPropertyValue("--people-columns")).toBe("minmax(8rem,1fr) 9rem 4.5rem");
    const tracks = (el: Element) => getComputedStyle(el).gridTemplateColumns.split(" ").length;
    expect(tracks(page.getByTestId("people-column-labels").element())).toBe(3);
    expect(tracks(rowOf("person0").element())).toBe(3);
  });

  it("gives each person a row headed by their name", async () => {
    await renderRoster(crowd(5));

    await expect.element(rowOf("person2").getByRole("rowheader")).toMatchTextContent("Person2");
    expect(rowOf("person2").getByRole("cell").elements().length).toBeGreaterThanOrEqual(6);
  });

  it("states the glucose unit in the column label", async () => {
    await renderRoster(crowd(5));

    await expect
      .element(page.getByTestId("people-column-labels"))
      .toMatchTextContent("Glucose, mg/dL");
  });
});

describe("PeopleRoster sorting", () => {
  const byGlucose = { column: PeopleSortColumn.Glucose, direction: PeopleSortDirection.Descending };

  it("shows plain column headings without a sort handler", async () => {
    await renderRoster(crowd(5));

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    expect(page.getByRole("columnheader").getByRole("button").elements()).toHaveLength(0);
  });

  it("marks the sorted column and only that one with aria-sort", async () => {
    await renderRoster(crowd(5), { sort: byGlucose, onSort: () => {} });

    const sorted = document.querySelectorAll("[role=columnheader][aria-sort]");
    expect(sorted).toHaveLength(1);
    expect(sorted[0].getAttribute("aria-sort")).toBe("descending");
    expect(sorted[0].textContent).toContain("Glucose");
  });

  it("asks for the column's sort when the viewer presses its heading", async () => {
    const onSort = vi.fn();
    await renderRoster(crowd(5), { onSort });

    await page.getByRole("button", { name: "Reservoir" }).click();

    expect(onSort).toHaveBeenCalledWith({
      column: PeopleSortColumn.Reservoir,
      direction: PeopleSortDirection.Ascending,
    });
  });

  it("sorts insulin on board highest first from its heading", async () => {
    const onSort = vi.fn();
    await renderRoster(crowd(5), { onSort });

    await page.getByRole("button", { name: "IOB, insulin on board" }).click();

    expect(onSort).toHaveBeenCalledWith({
      column: PeopleSortColumn.Iob,
      direction: PeopleSortDirection.Descending,
    });
  });

  it("keeps the alerts lock above the row's link, so its title shows on hover", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", activeAlertCount: undefined });
    await renderRoster(people);

    const lock = rowOf("person0").getByTitle(noAccessTitle);
    await expect.element(lock).toBeVisible();
    // Polled: a row is hit-tested as empty until it is first painted (ROW_ITEM).
    await expect.poll(() => aClickReaches(lock.element(), lock.element())).toBe(true);
  });
});

describe("a person's row", () => {
  const row = () => rowOf("person0");

  async function renderOne(overrides: Partial<TenantOverviewItem>) {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", ...overrides });
    return renderRoster(people);
  }

  it("shows value, trend with its label and delta for a current reading, and no age", async () => {
    await renderOne({});

    await expect.element(row().getByText("120", { exact: true })).toBeVisible();
    await expect.element(row().getByRole("img", { name: "stable" })).toBeVisible();
    await expect.element(row().getByTestId("bg-delta")).toMatchTextContent("+4");
    expect(row().getByTestId("reading-age").elements()).toHaveLength(0);
  });

  it("shows HIGH with no number and no unit for a reading past the sensor's range", async () => {
    const latest = { ...makePerson().latest!, mgdl: 401, delta: undefined };
    await renderOne({ latest: { ...latest, outsideSensorRange: SensorRangeSide.Above } });

    await expect.element(row().getByText("HIGH", { exact: true })).toBeVisible();
    expect(row().getByText("401").elements()).toHaveLength(0);
    expect(row().getByRole("img", { name: "stable" }).elements()).toHaveLength(0);
    expect(row().getByTestId("bg-unit").elements()).toHaveLength(0);
  });

  it("shows no value, unit or trend for a newest reading without a value", async () => {
    const latest = { ...makePerson().latest!, mgdl: 0 };
    await renderOne({ latest, status: GlucoseStatus.UrgentLow });

    await expect.element(row().getByText("—", { exact: true }).first()).toBeVisible();
    expect(row().getByText("0", { exact: true }).elements()).toHaveLength(0);
    expect(row().getByTestId("bg-unit").elements()).toHaveLength(0);
    expect(row().getByRole("img", { name: "stable" }).elements()).toHaveLength(0);
  });

  it("states the age by the server's clock on a device that is 10 minutes slow", async () => {
    const asked = Date.now();
    readServerClock(asked + 10 * 60_000, asked);
    try {
      await renderOne({ status: GlucoseStatus.Stale, lastReadingAt: minutesAgo(10) });

      await expect.element(row().getByTestId("reading-age")).toMatchTextContent(/20\s*m/);
    } finally {
      const reset = Date.now();
      readServerClock(reset, reset);
    }
  });

  it("states the age of the pump values by the server's clock on a device that is 15 minutes fast", async () => {
    const asked = Date.now();
    readServerClock(asked - 15 * 60_000, asked);
    try {
      const devices = { reservoirUnits: 120, reservoirAt: minutesAgo(20) };
      await renderRoster([makePerson({ devices })], { columns: [PeopleColumn.Reservoir] });

      await expect.element(page.getByTestId("pump-age")).toMatchTextContent(/^\s*5\s*m/);
    } finally {
      readServerClock(Date.now(), Date.now());
    }
  });

  it("states the age of a reading that is not current beside its value", async () => {
    await renderOne({ status: GlucoseStatus.Stale, lastReadingAt: minutesAgo(32) });

    await expect.element(row().getByTestId("reading-age")).toMatchTextContent(/32\s*m/);
  });

  it("states the age once, in its own column, when that column is shown", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      status: GlucoseStatus.Stale,
      lastReadingAt: minutesAgo(32),
    });
    await renderRoster(people, { columns: [PeopleColumn.Glucose, PeopleColumn.ReadingAge] });

    await expect.element(row().getByTestId("reading-age")).toMatchTextContent(/32\s*m/);
    expect(row().getByTestId("reading-age").elements()).toHaveLength(1);
    await expect.element(rowOf("person1").getByTestId("reading-age")).toMatchTextContent(/5\s*m/);
  });

  it("drops the range colour and shows the history icon for a stale reading", async () => {
    await renderOne({
      status: GlucoseStatus.Stale,
      lastReadingAt: minutesAgo(32),
    });

    const tile = row().getByText("120", { exact: true });
    await expect.element(tile).toBeVisible();
    expect(tile.element().className).toMatch(/bg-muted/);
    expect(tile.element().className).not.toMatch(/bg-glucose-/);
    await expect.element(row().getByTestId("age-history-icon")).toBeInTheDocument();
  });

  it("states a stale reading by value and age only, with no arrow and no delta", async () => {
    await renderOne({
      status: GlucoseStatus.Stale,
      lastReadingAt: minutesAgo(180),
    });

    await expect.element(row().getByText("120", { exact: true })).toBeVisible();
    expect(row().getByRole("img", { name: "stable" }).elements()).toHaveLength(0);
    expect(row().getByTestId("bg-delta").elements()).toHaveLength(0);
  });

  it("uses a neutral colour for a count with no active-alert reason", async () => {
    await renderOne({ activeAlertCount: 2 });

    const mark = row().getByTestId("alert-badge").getByTestId("alert-mark");
    await expect.element(mark).toBeVisible();
    expect(mark.element().getAttribute("class")).not.toMatch(/severity/);
  });

  it("colours the tile from the server status for a current reading", async () => {
    await renderOne({ status: GlucoseStatus.Low });

    const tile = row().getByText("120", { exact: true });
    await expect.element(tile).toBeVisible();
    expect(tile.element().className).toMatch(/bg-glucose-low/);
    expect(row().getByTestId("age-history-icon").elements()).toHaveLength(0);
  });

  it("shows a dash with no arrow and no delta when there is no reading", async () => {
    await renderOne({
      latest: undefined,
      lastReadingAt: undefined,
      status: GlucoseStatus.Unknown,
      recentReadings: [],
    });

    await expect.element(row().getByText("—")).toBeVisible();
    expect(row().getByRole("img", { name: "stable" }).elements()).toHaveLength(0);
    expect(row().getByTestId("bg-delta").elements()).toHaveLength(0);
    await expect.element(row().getByTestId("age-history-icon")).toBeInTheDocument();
  });

  it("labels a reading with no trend as unknown, never stable", async () => {
    await renderOne({
      latest: { mgdl: 120, delta: 1, direction: GlucoseDirection.None },
    });

    await expect.element(row().getByRole("img", { name: "unknown" })).toBeVisible();
    expect(row().getByRole("img", { name: "stable" }).elements()).toHaveLength(0);
  });

  it.each([
    ["null, as the API sends it", null as unknown as undefined],
    ["absent", undefined],
  ])("shows a lock and no badge when the alert count is %s", async (_name, activeAlertCount) => {
    await renderOne({ activeAlertCount });

    await expect.element(row().getByTitle(noAccessTitle)).toBeVisible();
    expect(row().getByTestId("alert-badge").elements()).toHaveLength(0);
  });

  it("shows the count in the severity colour and no lock when alerts are active", async () => {
    await renderOne({
      activeAlertCount: 3,
      attention: [
        {
          kind: TenantOverviewAttentionKind.ActiveAlert,
          level: NotificationUrgency.Hazard,
        },
      ],
    });

    const badge = row().getByTestId("alert-badge");
    await expect.element(badge).toMatchTextContent("3");
    await expect.element(badge.getByTestId("alert-mark")).toHaveClass(/text-severity-hazard/);
    expect(row().getByTitle(noAccessTitle).elements()).toHaveLength(0);
  });

  it("shows neither badge nor lock when there are no active alerts", async () => {
    await renderOne({ activeAlertCount: 0 });

    await expect.element(row().getByText("Person0")).toBeVisible();
    expect(row().getByTestId("alert-badge").elements()).toHaveLength(0);
    expect(row().getByTitle(noAccessTitle).elements()).toHaveLength(0);
  });

  it("draws the 3-hour trace only when there are readings", async () => {
    await renderOne({});
    await expect.element(row().getByTestId("person-trace")).toBeInTheDocument();
  });

  it("draws no trace without readings", async () => {
    await renderOne({ recentReadings: [] });

    await expect.element(row().getByText("Person0")).toBeVisible();
    expect(row().getByTestId("person-trace").elements()).toHaveLength(0);
  });
});

describe("PeopleRoster insulin and carbs on board", () => {
  it("shows insulin and carbs on board in cells of their own", async () => {
    await renderRoster(crowd(5));

    await expect.element(rowOf("person0").getByTestId("iob-cell")).toMatchTextContent(/1\.50?\s*U/);
    await expect.element(rowOf("person0").getByTestId("cob-cell")).toMatchTextContent("20 g");
  });

  it("leaves a figure the API does not know empty, with no zero", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      therapy: { iob: 0, iobKnown: false, cob: 0, cobKnown: false },
    });
    people[1] = makePerson({ slug: "person1", therapy: undefined });
    await renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("iob-cell")).toBeInTheDocument();
    for (const slug of ["person0", "person1"]) {
      expect(rowOf(slug).getByTestId("iob-cell").element().textContent?.trim()).toBe("");
      expect(rowOf(slug).getByTestId("cob-cell").element().textContent?.trim()).toBe("");
    }
  });

  it("dims a figure beside a reading that is not current", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      status: GlucoseStatus.Stale,
      lastReadingAt: minutesAgo(120),
    });
    await renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("iob-cell")).toHaveClass(/opacity-60/);
    await expect.element(rowOf("person0").getByTestId("cob-cell")).toHaveClass(/opacity-60/);
    expect(rowOf("person1").getByTestId("iob-cell").element().className).not.toMatch(/opacity-60/);
  });

  it("says so when the viewer has no access to a person's treatments", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", therapy: undefined });
    await renderRoster(people);

    await expect
      .element(
        rowOf("person0")
          .getByTestId("iob-cell")
          .getByTitle("You do not have access to this person's treatments")
      )
      .toBeVisible();
  });

  it("labels each figure below the wide layout, where no heading names it", async () => {
    await page.viewport(375, 900);
    await renderRoster(crowd(5));

    await expect
      .element(rowOf("person0").getByTestId("iob-cell"))
      .toMatchTextContent(/IOB\s*1\.50?\s*U/);
    await expect.element(rowOf("person0").getByTestId("cob-cell")).toMatchTextContent(/COB\s*20 g/);
  });
});

describe("PeopleRoster with the alerts column off", () => {
  it("keeps a person's active alerts beside their name", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", activeAlertCount: 2 });
    await renderRoster(people, { columns: [PeopleColumn.Glucose] });

    await expect
      .element(rowOf("person0").getByRole("rowheader").getByTestId("alert-badge"))
      .toBeVisible();
    expect(rowOf("person1").getByTestId("alert-badge").elements()).toHaveLength(0);
  });

  it("keeps the lock of a person whose alerts the viewer cannot read beside their name", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", activeAlertCount: undefined });
    await renderRoster(people, { columns: [PeopleColumn.Glucose] });

    await expect
      .element(rowOf("person0").getByRole("rowheader").getByTitle(noAccessTitle))
      .toBeVisible();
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
        { id: "t3", name: "Lab visit", hoursUntilEvent: -2, urgency: NotificationUrgency.Info },
      ],
    });
    people[1] = makePerson({ slug: "person1", trackers: [] });
    await renderRoster(people, { columns: [PeopleColumn.Glucose, PeopleColumn.Trackers] });

    const cell = rowOf("person0").getByTestId("trackers-cell");
    await expect.element(cell).toMatchTextContent(/Sensor\s*2d 2h/);
    await expect.element(cell).toMatchTextContent(/Warning:\s*Clinic visit\s*in 1d 6h/);
    await expect.element(cell).toMatchTextContent(/Lab visit\s*overdue/);
    expect(rowOf("person1").getByTestId("trackers-cell").element().textContent?.trim()).toBe("");
  });

  it("says so when the viewer has no access to a person's trackers", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", trackers: undefined });
    await renderRoster(people, { columns: [PeopleColumn.Glucose, PeopleColumn.Trackers] });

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
    await renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("pump-cell")).toMatchTextContent("120 U");
    await expect
      .element(rowOf("person0").getByTestId("pump-battery-cell"))
      .toMatchTextContent("80%");
    expect(rowOf("person0").getByTestId("pump-cell").element().textContent).not.toContain("%");
  });

  it("leaves the pump cells empty, with no zero, when devices is null", async () => {
    const people = crowd(5);
    people[0] = makePerson({ slug: "person0", devices: undefined });
    await renderRoster(people);

    const cell = rowOf("person0").getByTestId("pump-cell");
    await expect.element(cell).toBeInTheDocument();
    expect(cell.element().textContent?.trim()).toBe("");
    expect(rowOf("person0").getByTestId("pump-battery-cell").element().textContent?.trim()).toBe(
      ""
    );
  });

  it("shows the age of each pump value beside it", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      devices: {
        reservoirUnits: 120,
        pumpBatteryPercent: 85,
        reservoirAt: minutesAgo(120),
        pumpBatteryAt: minutesAgo(300),
      },
    });
    await renderRoster(people);

    await expect
      .element(rowOf("person0").getByTestId("pump-cell"))
      .toMatchTextContent(/120 U\s*2\s*h/);
    await expect
      .element(rowOf("person0").getByTestId("pump-battery-cell"))
      .toMatchTextContent(/85%\s*5\s*h/);
  });

  it("shows the age beside a battery reading that has no reservoir", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      devices: { pumpBatteryPercent: 40, pumpBatteryAt: minutesAgo(120) },
    });
    await renderRoster(people);

    await expect
      .element(rowOf("person0").getByTestId("pump-battery-cell"))
      .toMatchTextContent(/40%\s*2\s*h/);
    expect(rowOf("person0").getByTestId("pump-cell").element().textContent?.trim()).toBe("");
  });

  it("shows no pump age without a snapshot time", async () => {
    const people = crowd(5);
    people[0] = makePerson({
      slug: "person0",
      devices: { reservoirUnits: 120, pumpBatteryPercent: 85 },
    });
    await renderRoster(people);

    await expect.element(rowOf("person0").getByTestId("pump-cell")).toBeInTheDocument();
    expect(page.getByTestId("pump-age").elements()).toHaveLength(0);
  });
});

describe("PeopleRoster reasons", () => {
  it("shows a flagged person's reasons under the name and none for others", async () => {
    await renderRoster(crowd(5, ["person1"]));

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
    await renderRoster(people);

    await expect
      .element(page.getByTestId("people-column-labels"))
      .toMatchTextContent("Glucose, mmol/L");
    const row = rowOf("person0");
    await expect.element(row.getByText("5.5", { exact: true })).toBeVisible();
    await expect.element(row.getByTestId("bg-delta")).toMatchTextContent("+1.0");
    await expect.element(row.getByTestId("bg-delta")).toMatchTextContent("mmol/L");
  });
});

describe("PeopleRoster on a narrow container", () => {
  afterEach(async () => {
    await page.viewport(1100, 900);
  });

  it.each([320, 375, 768])(
    "fits every row without overflow or a clipped name at %ipx",
    async (width) => {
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
      await renderRoster(people);

      await expect.element(page.getByTestId("person-row").first()).toBeVisible();
      for (const row of personRows()) {
        expect(row.scrollWidth).toBeLessThanOrEqual(row.clientWidth);
        const name = row.querySelector("p")!;
        expect(name.scrollWidth).toBeLessThanOrEqual(name.clientWidth);
      }
      for (const age of page.getByTestId("reading-age").elements()) {
        expect(age.scrollWidth).toBeLessThanOrEqual(age.clientWidth);
      }
    }
  );

  it("hides the column labels and shows the unit beside the value below the wide layout", async () => {
    await page.viewport(375, 900);
    await renderRoster(crowd(5));

    await expect.element(page.getByTestId("person-row").first()).toBeVisible();
    expect(page.getByTestId("people-column-labels").element()).not.toBeVisible();
    await expect.element(rowOf("person0").getByText("mg/dL").first()).toBeVisible();
  });
});

describe("PeopleRoster row density", () => {
  it("keeps a row with no reasons, a trace and pump cells to 48px", async () => {
    await renderRoster(crowd(5));

    await expect.element(rowOf("person0").getByTestId("person-trace")).toBeInTheDocument();
    await expect.element(rowOf("person0").getByTestId("pump-cell")).toBeVisible();
    // A row skips layout until it is first painted (ROW_ITEM), and holds a placeholder height until then.
    await expect
      .poll(() => Math.max(...personRows().map((row) => row.getBoundingClientRect().height)))
      .toBeLessThanOrEqual(48);
  });
});
