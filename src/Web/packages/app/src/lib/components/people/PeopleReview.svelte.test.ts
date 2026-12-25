import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  DiabetesPopulation,
  GlucoseStatus,
  NotificationUrgency,
  PeopleSortColumn,
  PeopleSortDirection,
  TenantOverviewAttentionKind,
  TenantReviewUnavailable,
  type PeopleSort,
  type TenantOverviewItem,
  type TenantReviewPerson,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
vi.mock("#lib/api/generated/flagRules.generated.remote.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  getFlagRuleFacts: (await import("./flag-rule-fixtures.js")).flagRuleFactsQuery,
}));

import PeopleRoster from "./PeopleRoster.svelte";
import { makePerson, makeReview, makeReviewEntry, makeStatistics } from "./people-fixtures.js";
import type { ReviewDays, ReviewState } from "./review-lens.js";
import { makeRuleReason, ruleAttention } from "./flag-rule-fixtures.js";
import { untilAClickOn } from "./roster-clicks.js";

function crowd(count: number): TenantOverviewItem[] {
  return Array.from({ length: count }, (_, i) => makePerson({ slug: `person${i}` }));
}

function ready(entries: TenantReviewPerson[], days: ReviewDays = 14): ReviewState {
  return { status: "ready", response: makeReview(entries), days, refreshing: false };
}

async function renderReview(
  people: TenantOverviewItem[],
  review: ReviewState,
  props: {
    split?: boolean;
    sort?: PeopleSort | null;
    onSort?: (sort: PeopleSort | null) => void;
  } = {}
) {
  return render(PeopleRoster, {
    props: { people, review, ...props },
  });
}

/** Everyone in the crowd with the same statistics. */
async function renderAll(
  people: TenantOverviewItem[],
  statistics: Parameters<typeof makeStatistics>[0] = {}
) {
  return renderReview(
    people,
    ready(people.map((p) => makeReviewEntry(p, { statistics: makeStatistics(statistics) })))
  );
}

/** The table row of the person with that name, which holds their name link and every cell. */
function rowOf(name: string): HTMLElement {
  const link = page
    .getByTestId("person-row")
    .elements()
    .find((el) => el.querySelector("p")?.textContent?.trim() === name);
  const row = link?.closest<HTMLElement>('[role="row"]');
  if (!row) throw new Error(`no row for ${name}`);
  return row;
}

function cellOf(name: string, testId: string) {
  return rowOf(name).querySelector<HTMLElement>(`[data-testid="${testId}"]`);
}

function textOf(el: Element | null | undefined) {
  return el?.textContent?.replace(/\s+/g, " ").trim();
}

function linkedNames() {
  return page
    .getByTestId("person-row")
    .elements()
    .map((link) => link.querySelector("p")?.textContent?.trim());
}

function headingNames() {
  return page
    .getByRole("heading")
    .elements()
    .map((h) => textOf(h));
}

beforeEach(async () => {
  await page.viewport(1100, 900);
});

describe("Review rows", () => {
  it("shows each person's figures with their percent signs", async () => {
    await renderAll(crowd(5));

    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    expect(textOf(cellOf("Person0", "review-gmi"))).toBe("7.1%");
    expect(textOf(cellOf("Person0", "review-cv"))).toBe("34%");
    expect(textOf(cellOf("Person0", "review-ranges"))).toContain("62%");
    expect(textOf(cellOf("Person0", "review-below"))).toContain("4.0%");
    expect(textOf(cellOf("Person0", "review-below"))).toContain("1.0%");
  });

  it("states an empty figure in words for a screen reader", async () => {
    await renderAll(crowd(5), { gmi: undefined, coefficientOfVariation: undefined });

    await expect.element(page.getByTestId("review-cv").first()).toBeVisible();
    for (const id of ["review-gmi", "review-cv"]) {
      expect(cellOf("Person0", id)?.querySelector('[aria-label="No figure"]')).not.toBeNull();
    }
  });

  it("labels the time in range, the low band and the wear in words only where the column labels are hidden", async () => {
    await renderAll(crowd(5), { cgmActivePercent: 55, lowWear: true });
    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    const row = rowOf("Person0");
    const words = [...row.querySelectorAll("span")].filter((el) =>
      ["in range", "below 70", "Sensor wear"].includes(el.textContent?.trim() ?? "")
    );
    expect(words).toHaveLength(3);
    for (const word of words) {
      expect(word.getBoundingClientRect().width).toBeLessThanOrEqual(1);
    }

    await page.viewport(390, 900);
    await expect
      .poll(() => words.every((word) => word.getBoundingClientRect().width > 8))
      .toBe(true);
  });

  it("names every column", async () => {
    await renderAll(crowd(5));

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    for (const name of ["Person", "Time in ranges", "Glucose by hour"]) {
      await expect.element(page.getByRole("columnheader", { name, exact: true })).toBeVisible();
    }
    for (const name of [/^Below 70\s*Below 54$/, /^TIR change/, /^GMI/, /^CV/, /^Sensor wear/]) {
      await expect.element(page.getByRole("columnheader", { name })).toBeVisible();
    }
    expect(page.getByTestId("people-column-labels").element().textContent).not.toContain(
      "Pump battery"
    );
  });

  it("keeps the people, the sections and their order the same as in the Now lens", async () => {
    const people = [
      makePerson({ slug: "zoe" }),
      makePerson({
        slug: "amy",
        status: GlucoseStatus.Low,
        attention: [
          {
            kind: TenantOverviewAttentionKind.GlucoseOutOfRange,
            level: NotificationUrgency.Urgent,
          },
        ],
      }),
      ...crowd(4),
    ];
    const now = await render(PeopleRoster, {
      props: { people, split: true },
    });
    await expect.element(page.getByText("Zoe")).toBeVisible();
    const nowNames = linkedNames();
    const nowHeadings = headingNames();
    await now.unmount();

    await renderReview(people, ready(people.map((p) => makeReviewEntry(p))), { split: true });
    await expect.element(page.getByText("Zoe")).toBeVisible();

    expect(linkedNames()).toEqual(nowNames);
    expect(headingNames()).toEqual(nowHeadings);
    expect(nowHeadings).toEqual(["Flagged 1", "Other people 5"]);
  });

  it("flags a person by the viewer's own rule and states the rule's reason, as in the Now lens", async () => {
    const people = [
      makePerson({ slug: "zoe" }),
      makePerson({
        slug: "amy",
        attention: [ruleAttention(makeRuleReason(), NotificationUrgency.Warn)],
      }),
      ...crowd(4),
    ];
    const description = "Below 70 6.5% (14 days). Your rule: above 4%.";
    const now = await render(PeopleRoster, { props: { people, split: true } });
    await expect
      .element(page.getByRole("button", { name: "1 flag" }))
      .toHaveAccessibleDescription(description);
    await now.unmount();

    await renderReview(people, ready(people.map((p) => makeReviewEntry(p))), { split: true });

    await expect
      .element(page.getByRole("button", { name: "1 flag" }))
      .toHaveAccessibleDescription(description);
    expect(headingNames()).toEqual(["Flagged 1", "Other people 5"]);
  });

  it("joins the entries to the people on tenant id, not on position", async () => {
    const people = crowd(5);
    const entries = people
      .map((p, i) =>
        makeReviewEntry(p, {
          statistics: makeStatistics({ gmi: 6 + i }),
        })
      )
      .reverse();
    await renderReview(people, ready(entries));

    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    expect(textOf(cellOf("Person0", "review-gmi"))).toBe("6.0%");
    expect(textOf(cellOf("Person4", "review-gmi"))).toBe("10.0%");
  });

  it("keeps the table and its headings at 4 people", async () => {
    await renderAll(crowd(4));

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    expect(page.getByTestId("review-row").elements()).toHaveLength(4);
    expect(page.getByTestId("review-bar").elements()).toHaveLength(4);
  });
});

describe("Review target group", () => {
  const PREGNANT = {
    targetGroup: DiabetesPopulation.PregnancyType1,
    thresholds: {
      veryLow: 54,
      low: 63,
      high: 140,
      veryHigh: 250,
      sufficientWear: 70,
    },
  };

  async function renderMixed(props: Parameters<typeof renderReview>[2] = {}) {
    const people = crowd(5);
    const state = ready(
      people.map((person, i) =>
        makeReviewEntry(person, {
          statistics: makeStatistics(i === 4 ? PREGNANT : {}),
        })
      )
    );
    if (state.status !== "ready") throw new Error("not ready");
    await renderReview(
      people,
      { ...state, response: { ...state.response, thresholds: undefined } },
      props
    );
  }

  it("names the group only of a person who is not in the default group", async () => {
    await renderMixed();

    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    expect(cellOf("Person0", "review-target-group")).toBeNull();
    expect(textOf(cellOf("Person4", "review-target-group"))).toBe("Pregnancy, type 1");
    expect(page.getByTestId("review-target-group").elements()).toHaveLength(1);
  });

  it("names no edge in a column heading when the people have different edges", async () => {
    await page.viewport(1440, 900);
    await renderMixed({ onSort: vi.fn() });

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    await expect
      .element(page.getByRole("columnheader", { name: /^Below range\s*Very low$/ }))
      .toBeVisible();
    await expect
      .element(
        page.getByRole("button", {
          name: "Sensor wear, limited data under 70%",
        })
      )
      .toBeVisible();
  });

  it("names each band by the edge of the person's own group, as the API states it", async () => {
    await renderMixed();

    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    expect(textOf(cellOf("Person0", "review-below"))).toContain("below 70");
    expect(textOf(cellOf("Person4", "review-below"))).toContain("below 63");
  });
});

describe("Review flags", () => {
  it.each(["timeInRangePercent", "timeBelow", "timeVeryLow", "gmi", "cv", "sensorWornPercent"])(
    "marks no cell for a flag about %s: the trigger beside the name states it",
    async (field) => {
      const people = crowd(5);
      people[0] = makePerson({
        slug: "person0",
        attention: [ruleAttention(makeRuleReason({ field, label: "Flag label" }))],
      });
      await renderReview(people, ready(people.map((p) => makeReviewEntry(p))));

      await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
      const row = rowOf("Person0");
      expect(row.querySelectorAll(".lucide-flag")).toHaveLength(1);
      expect(row.querySelector('[role="rowheader"] .lucide-flag')).not.toBeNull();
      for (const id of [
        "review-ranges",
        "review-below",
        "review-gmi",
        "review-cv",
        "review-wear",
      ]) {
        expect(textOf(cellOf("Person0", id))).toBe(textOf(cellOf("Person1", id)));
      }
    }
  );
});

describe("Review glucose by hour", () => {
  it("draws each person's profile and names the hours of its lowest median and highest 95th percentile", async () => {
    await renderAll(crowd(5));

    const profile = page.getByTestId("review-profile").first();
    await expect.element(profile).toBeVisible();
    const label = profile.element().getAttribute("aria-label") ?? "";
    expect(label).toMatch(
      /^Glucose by hour\. Lowest median at .+\. Highest 95th percentile at .+\.$/
    );
    expect(label).not.toContain("Limited data");
    expect(profile.element().hasAttribute("data-limited")).toBe(false);
  });

  it("hatches the profile and says so when the sensor was worn too little", async () => {
    await renderAll(crowd(5), { cgmActivePercent: 55, lowWear: true });

    const profile = page.getByTestId("review-profile").first();
    await expect.element(profile).toBeVisible();
    expect(profile.element().hasAttribute("data-limited")).toBe(true);
    expect(profile.element().getAttribute("aria-label")).toMatch(/Limited data\.$/);
  });

  it("draws no profile when the API gives none", async () => {
    await renderAll(crowd(5), { hourlyProfile: undefined });

    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    expect(page.getByTestId("review-profile").elements()).toHaveLength(0);
  });

  it("hides the profile column below the widest layout", async () => {
    await page.viewport(800, 900);
    await renderAll(crowd(5));

    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    for (const el of page.getByTestId("review-profile").elements()) {
      expect(el.getBoundingClientRect().width).toBe(0);
    }
  });
});

describe("Review sorting", () => {
  const byGri = { column: PeopleSortColumn.Gri, direction: PeopleSortDirection.Descending };

  it("offers the range sorts from the Time in ranges heading", async () => {
    const onSort = vi.fn();
    await renderReview(crowd(5), ready(crowd(5).map((p) => makeReviewEntry(p))), { onSort });

    await page.getByTestId("ranges-sort").click();
    for (const name of [
      "Glycemia Risk Index, highest first",
      "Time in range, lowest first",
      "Below 70, highest first",
      "Above 180, highest first",
    ]) {
      await expect.element(page.getByRole("menuitemradio", { name })).toBeVisible();
    }
    await page.getByRole("menuitemradio", { name: "Time in range, lowest first" }).click();

    expect(onSort).toHaveBeenCalledWith({
      column: PeopleSortColumn.TimeInRange,
      direction: PeopleSortDirection.Ascending,
    });
  });

  it("sorts by the Glycemia Risk Index, highest first, on a click on the Time in ranges heading", async () => {
    const onSort = vi.fn();
    await renderReview(crowd(5), ready(crowd(5).map((p) => makeReviewEntry(p))), { onSort });

    await page.getByRole("button", { name: "Time in ranges, sort by Glycemia Risk Index" }).click();

    expect(onSort).toHaveBeenCalledWith(byGri);
  });

  it("marks the ranges column sorted and offers to remove the sort", async () => {
    const onSort = vi.fn();
    await renderReview(crowd(5), ready(crowd(5).map((p) => makeReviewEntry(p))), {
      sort: byGri,
      onSort,
    });

    const header = page.getByTestId("ranges-sort").element().closest("[role=columnheader]")!;
    expect(header.getAttribute("aria-sort")).toBe("descending");
    expect(document.querySelectorAll("[role=columnheader][aria-sort]")).toHaveLength(1);

    await page.getByTestId("ranges-sort").click();
    await page.getByRole("menuitem", { name: "Remove the sort" }).click();

    expect(onSort).toHaveBeenCalledWith(null);
  });

  it("sorts the low band highest first on the first press", async () => {
    const onSort = vi.fn();
    await renderReview(crowd(5), ready(crowd(5).map((p) => makeReviewEntry(p))), { onSort });

    await page.getByRole("button", { name: /^Below 70/ }).click();

    expect(onSort).toHaveBeenCalledWith({
      column: PeopleSortColumn.TimeBelow,
      direction: PeopleSortDirection.Descending,
    });
  });

  it("marks the low band column sorted for a very low sort", async () => {
    await renderReview(crowd(5), ready(crowd(5).map((p) => makeReviewEntry(p))), {
      sort: { column: PeopleSortColumn.TimeVeryLow, direction: PeopleSortDirection.Descending },
      onSort: () => {},
    });

    await expect.element(page.getByTestId("people-column-labels")).toBeVisible();
    const sorted = document.querySelectorAll("[role=columnheader][aria-sort]");
    expect(sorted).toHaveLength(1);
    expect(sorted[0].textContent).toContain("Below 54");
  });
});

describe("Review in mmol/L", () => {
  beforeEach(() => {
    glucoseUnits.current = "mmol";
  });
  afterEach(() => {
    glucoseUnits.current = "mg/dl";
  });

  it("names the bands by their thresholds in the viewer's unit, each to one place", async () => {
    await renderReview(crowd(5), ready(crowd(5).map((p) => makeReviewEntry(p))), {
      onSort: () => {},
    });

    await expect
      .element(page.getByRole("columnheader", { name: /^Below 3\.9\s*Below 3\.0$/ }))
      .toBeVisible();
    await page.getByTestId("ranges-sort").click();
    await expect
      .element(page.getByRole("menuitemradio", { name: "Above 10.0, highest first" }))
      .toBeVisible();
  });
});

describe("Review rows while the review is read again", () => {
  it("shows the placeholder for a person with no entry, and the figures of everyone else", async () => {
    const people = crowd(5);
    const state = ready(people.slice(1).map((p) => makeReviewEntry(p)));
    if (state.status !== "ready") throw new Error("not ready");
    await renderReview(people, { ...state, refreshing: true });

    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    expect(page.getByTestId("review-loading").elements()).toHaveLength(1);
    expect(cellOf("Person0", "review-loading")).not.toBeNull();
    expect(page.getByTestId("review-notice").elements()).toHaveLength(0);
  });
});

describe("Review change", () => {
  async function changeOf(change: number | undefined) {
    await renderAll(crowd(5), { timeInRangeChange: change });
    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    return rowOf("Person0");
  }

  it("shows an up arrow, the size and a label for a rise", async () => {
    const row = await changeOf(4);

    const change = row.querySelector('[data-testid="review-change"]')!;
    expect(change.getAttribute("aria-label")).toBe("Up 4 points from the previous 14 days");
    expect(change.textContent?.trim()).toBe("4");
    expect(change.querySelector(".lucide-arrow-up")).not.toBeNull();
    expect(change.querySelector(".lucide-arrow-down")).toBeNull();
  });

  it("shows a down arrow, the size and a label for a fall", async () => {
    const row = await changeOf(-12);

    const change = row.querySelector('[data-testid="review-change"]')!;
    expect(change.getAttribute("aria-label")).toBe("Down 12 points from the previous 14 days");
    expect(change.textContent?.trim()).toBe("12");
    expect(change.querySelector(".lucide-arrow-down")).not.toBeNull();
    expect(change.querySelector(".lucide-arrow-up")).toBeNull();
  });

  it("shows 0 and no arrow for no change", async () => {
    const row = await changeOf(0);

    const change = row.querySelector('[data-testid="review-change"]')!;
    expect(change.textContent?.trim()).toBe("0");
    expect(change.querySelector("svg")).toBeNull();
  });

  it.each([
    [0.4, "Up less than 1 point from the previous 14 days", "up"],
    [-0.4, "Down less than 1 point from the previous 14 days", "down"],
  ])("does not call a change of %f no change", async (value, label, direction) => {
    const row = await changeOf(value);

    const change = row.querySelector('[data-testid="review-change"]')!;
    expect(change.getAttribute("aria-label")).toBe(label);
    expect(change.textContent?.trim()).toBe("<1");
    expect(change.querySelector(`.lucide-arrow-${direction}`)).not.toBeNull();
  });

  it("shows nothing for a change the API does not give", async () => {
    const row = await changeOf(undefined);

    expect(row.querySelector('[data-testid="review-change"]')).toBeNull();
  });

  it("names the period it was read for", async () => {
    const people = crowd(5);
    await renderReview(
      people,
      ready(
        people.map((p) => makeReviewEntry(p)),
        90
      )
    );

    await expect.element(page.getByTestId("review-gmi").first()).toBeVisible();
    expect(cellOf("Person0", "review-change")?.getAttribute("aria-label")).toBe(
      "Up 4 points from the previous 90 days"
    );
  });
});

describe("Review states", () => {
  async function renderStates(entry: Partial<TenantReviewPerson>) {
    const people = crowd(5);
    await renderReview(
      people,
      ready(people.map((p, i) => makeReviewEntry(p, i === 0 ? entry : {})))
    );
  }

  it("states a history limit with a lock", async () => {
    await renderStates({
      unavailable: TenantReviewUnavailable.HistoryLimited,
      statistics: undefined,
    });

    const notice = page.getByTestId("review-notice");
    await expect
      .element(notice)
      .toMatchTextContent("24 hours only. Statistics for a period are not available.");
    expect(notice.element().querySelector(".lucide-lock")).not.toBeNull();
    expect(cellOf("Person0", "review-gmi")).toBeNull();
    expect(page.getByTestId("review-gmi").elements()).toHaveLength(4);
  });

  it("states missing report access with a lock", async () => {
    await renderStates({
      unavailable: TenantReviewUnavailable.NoReportAccess,
      statistics: undefined,
    });

    const notice = page.getByTestId("review-notice");
    await expect
      .element(notice)
      .toMatchTextContent("You do not have access to this person's reports.");
    expect(notice.element().querySelector(".lucide-lock")).not.toBeNull();
  });

  it("states a failed build with no lock", async () => {
    await renderStates({
      unavailable: TenantReviewUnavailable.Failed,
      statistics: undefined,
    });

    const notice = page.getByTestId("review-notice");
    await expect.element(notice).toMatchTextContent("The statistics did not load.");
    expect(notice.element().querySelector(".lucide-lock")).toBeNull();
  });

  it("states that the statistics did not load for a person with no entry", async () => {
    const people = crowd(5);
    await renderReview(people, ready(people.slice(1).map((p) => makeReviewEntry(p))));

    const notice = page.getByTestId("review-notice");
    await expect.element(notice).toMatchTextContent("The statistics did not load.");
    expect(cellOf("Person0", "review-notice")).not.toBeNull();
    expect(page.getByTestId("review-notice").elements()).toHaveLength(1);
  });

  it("states a period with no readings in a cell that spans the figures", async () => {
    await renderStates({
      statistics: {
        timeInRange: undefined,
        gmi: undefined,
        coefficientOfVariation: undefined,
        cgmActivePercent: undefined,
        timeInRangeChange: undefined,
        reliability: { meetsReliabilityCriteria: false, daysOfData: 0 },
      },
    });

    const notice = page.getByTestId("review-notice");
    await expect.element(notice).toMatchTextContent("No readings in this period.");
    expect(notice.element().closest("[role=cell]")?.getAttribute("aria-colspan")).toBe("7");
    expect(page.getByTestId("review-wear").elements()).toHaveLength(4);
  });

  it("shows a placeholder, not zeros, while the read is loading", async () => {
    const people = crowd(5);
    await renderReview(people, { status: "loading" });

    await expect.element(page.getByTestId("review-loading").first()).toBeVisible();
    expect(page.getByTestId("review-loading").elements()).toHaveLength(5);
    expect(page.getByTestId("people-column-labels").element().textContent).toContain(
      "Time in ranges"
    );
    expect(document.body.textContent).not.toContain("0%");
  });

  it("keeps the person cells and adds nothing to the rows when the read failed", async () => {
    const people = crowd(5);
    await renderReview(people, { status: "failed" });

    await expect.element(page.getByText("Person0")).toBeVisible();
    expect(linkedNames()).toEqual(people.map((p) => p.displayName));
    expect(page.getByTestId("review-notice").elements()).toHaveLength(0);
    expect(page.getByTestId("review-loading").elements()).toHaveLength(0);
  });
});

describe("Review reliability", () => {
  async function renderMixed() {
    const people = crowd(5);
    await renderReview(
      people,
      ready(
        people.map((p, i) =>
          makeReviewEntry(p, {
            statistics: makeStatistics(
              i === 0 ? { reliability: { meetsReliabilityCriteria: false, daysOfData: 3 } } : {}
            ),
          })
        )
      )
    );
  }

  function hatchOf(bar: Element) {
    return getComputedStyle(bar.lastElementChild!).backgroundImage;
  }

  it("hatches the bar and marks the time in range, not the wear, when the period is not reliable", async () => {
    await renderMixed();

    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();
    const row = rowOf("Person0");
    const bar = row.querySelector('[data-testid="review-bar"]')!;
    const limited = row.querySelector('[data-testid="review-limited"]')!;
    expect(bar.hasAttribute("data-hatched")).toBe(true);
    expect(hatchOf(bar)).not.toBe("none");
    expect(bar.getAttribute("aria-label")).toMatch(/Limited data$/);
    expect(limited.closest('[data-testid="review-ranges"]')).not.toBeNull();
    expect(limited.textContent).toContain("Limited data");
    expect(limited.className).toContain("text-muted-foreground");
    expect(limited.querySelector(".lucide-circle-dashed")).not.toBeNull();
    expect(limited.querySelector(".lucide-triangle-alert")).toBeNull();
    expect(row.querySelector('[data-testid="review-wear"]')?.textContent).not.toContain(
      "Limited data"
    );
  });

  it("keeps the limited data mark and the name above the row's link, so their titles show on hover", async () => {
    await renderMixed();

    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();
    const row = rowOf("Person0");
    for (const el of [
      row.querySelector('[data-testid="review-limited"]')!,
      row.querySelector("p")!,
    ]) {
      await untilAClickOn(el, el);
    }
  });

  it("leaves a reliable period solid and unmarked", async () => {
    await renderMixed();

    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();
    const row = rowOf("Person1");
    const bar = row.querySelector('[data-testid="review-bar"]')!;
    expect(bar.hasAttribute("data-hatched")).toBe(false);
    expect(hatchOf(bar)).toBe("none");
    expect(row.querySelector('[data-testid="review-limited"]')).toBeNull();
  });

  it("names every band of the bar, so no range is read by colour alone", async () => {
    await renderMixed();

    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();
    const bar = rowOf("Person1").querySelector('[data-testid="review-bar"]')!;
    expect(bar.getAttribute("role")).toBe("img");
    expect(bar.getAttribute("aria-label")).toBe(
      "Very low 1%, low 3%, in range 62%, high 24%, very high 10%"
    );
  });
});

describe("Review row at a narrow width", () => {
  it.each([320, 375])(
    "keeps the row inside its box at %ipx, with the figures under the name and the wide columns hidden",
    async (width) => {
      await page.viewport(width, 900);
      const people = crowd(5);
      people[0] = makePerson({
        slug: "person0",
        displayName: "Alexandria Montgomery",
      });
      await renderReview(
        people,
        ready(
          people.map((p) =>
            makeReviewEntry(p, {
              statistics: makeStatistics({
                timeInRangeChange: -12,
                cgmActivePercent: 55,
                lowWear: true,
                reliability: { meetsReliabilityCriteria: false, daysOfData: 2 },
              }),
            })
          )
        )
      );

      await expect.element(page.getByTestId("person-row").first()).toBeVisible();
      for (const row of page.getByTestId("review-row").elements()) {
        expect(row.scrollWidth).toBeLessThanOrEqual(row.clientWidth);
        const name = row.querySelector("p")!;
        expect(name.scrollWidth).toBeLessThanOrEqual(name.clientWidth);
        const shown = [
          "review-bar",
          "review-below",
          "review-change",
          "review-wear",
          "review-limited",
        ].map((id) => row.querySelector(`[data-testid="${id}"]`)!);
        const nameBottom = name.getBoundingClientRect().bottom;
        for (const el of shown) {
          const box = el.getBoundingClientRect();
          expect(box.width).toBeGreaterThan(0);
          expect(box.top).toBeGreaterThanOrEqual(nameBottom);
          expect(box.right).toBeLessThanOrEqual(row.getBoundingClientRect().right);
        }
      }
      for (const hidden of ["review-gmi", "review-cv", "review-profile"]) {
        for (const el of page.getByTestId(hidden).elements()) {
          expect(el.getBoundingClientRect().width).toBe(0);
        }
      }
      expect(
        page.getByTestId("people-column-labels").element().getBoundingClientRect().height
      ).toBe(0);
    }
  );
});
