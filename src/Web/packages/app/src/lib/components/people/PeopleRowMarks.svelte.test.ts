import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  FlagRuleComparison,
  FlagRuleSource,
  NotificationUrgency,
  TenantOverviewAttentionKind,
  type TenantOverviewItem,
  type TenantReviewStatistics,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
vi.mock("#lib/api/generated/flagRules.generated.remote.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  getFlagRuleFacts: (await import("./flag-rule-fixtures.js")).flagRuleFactsQuery,
}));

import PeopleRoster from "./PeopleRoster.svelte";
import { makeRuleReason, ruleAttention } from "./flag-rule-fixtures.js";
import { makePerson, makeReview, makeReviewEntry, makeStatistics } from "./people-fixtures.js";
import { untilAClickOn } from "./roster-clicks.js";
import type { ReviewState } from "./review-lens.js";

const ward = { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" };

const tirFlag = ruleAttention(
  makeRuleReason({
    ruleId: "00000000-0000-7000-8000-000000000002",
    source: FlagRuleSource.Team,
    team: ward,
    field: "timeInRangePercent",
    label: "Time in consensus range",
    value: 43.6,
    comparison: FlagRuleComparison.Below,
    ruleValue: 50,
  })
);
const belowFlag = ruleAttention(makeRuleReason({ coverage: 40 }), NotificationUrgency.Hazard);

function alertReason(level: NotificationUrgency, alertNames?: string[]) {
  return { kind: TenantOverviewAttentionKind.ActiveAlert, level, alertNames };
}

function crowd(first: Partial<TenantOverviewItem>): TenantOverviewItem[] {
  return Array.from({ length: 5 }, (_, i) =>
    makePerson({ slug: `person${i}`, ...(i === 0 ? first : {}) })
  );
}

function review(
  people: TenantOverviewItem[],
  first: Partial<TenantReviewStatistics> = {}
): ReviewState {
  const entries = people.map((person, i) =>
    makeReviewEntry(person, { statistics: makeStatistics(i === 0 ? first : {}) })
  );
  return { status: "ready", response: makeReview(entries), days: 14, refreshing: false };
}

async function renderNow(first: Partial<TenantOverviewItem>, onSelect = vi.fn()) {
  await render(PeopleRoster, { props: { people: crowd(first), onSelect } });
  return onSelect;
}

async function renderReview(
  first: Partial<TenantOverviewItem>,
  statistics: Partial<TenantReviewStatistics> = {},
  onSelect = vi.fn()
) {
  const people = crowd(first);
  await render(PeopleRoster, { props: { people, review: review(people, statistics), onSelect } });
  return onSelect;
}

function rowOf(slug: string): HTMLElement {
  const row = document.querySelector<HTMLElement>(`[data-row="${slug}"]`);
  if (!row) throw new Error(`no row for ${slug}`);
  return row;
}

/** The classes of the alert icon inside its button, which carry the severity colour. */
function alertTone(trigger: Element): string {
  return trigger.querySelector('[data-testid="alert-mark"]')!.getAttribute("class") ?? "";
}

function textOf(el: Element | null | undefined) {
  return el?.textContent?.replace(/\s+/g, " ").trim();
}

beforeEach(async () => {
  await page.viewport(1440, 900);
});

describe("A row's flag trigger", () => {
  it("shows one flag as the icon alone, named and described for a screen reader", async () => {
    await renderNow({ attention: [tirFlag] });

    const trigger = page.getByRole("button", { name: "1 flag", exact: true });
    await expect.element(trigger).toBeVisible();
    await expect
      .element(trigger)
      .toHaveAccessibleDescription("TIR 43.6% (14 days). Rule: below 50%.");
    expect(trigger.element().querySelector("svg.lucide-flag")).not.toBeNull();
    expect(page.getByTestId("flag-count").elements()).toHaveLength(0);
    expect(trigger.element().className).not.toMatch(/severity/);
  });

  it("puts the number first for two flags and describes each, with a marked level and limited data", async () => {
    await renderNow({ attention: [tirFlag, belowFlag] });

    const trigger = page.getByRole("button", { name: "2 flags", exact: true });
    await expect.element(trigger).toBeVisible();
    expect(textOf(trigger.element())).toBe("2");
    expect(trigger.element().firstElementChild?.getAttribute("data-testid")).toBe("flag-count");
    await expect
      .element(trigger)
      .toHaveAccessibleDescription(
        "TIR 43.6% (14 days). Rule: below 50%. Below 70 6.5% (14 days). Your rule: above 4%. Limited data: sensor worn 40% of the time. Level: Hazard."
      );
  });

  it("counts a rule two owners hold the same once", async () => {
    const other = {
      ...tirFlag,
      rule: { ...tirFlag.rule!, ruleId: "00000000-0000-7000-8000-000000000003" },
    };
    await renderNow({ attention: [tirFlag, other] });

    await expect.element(page.getByRole("button", { name: "1 flag", exact: true })).toBeVisible();
  });

  it("shows no trigger and no flag line for a person with no flag, and no flag line for one with flags", async () => {
    await renderNow({ attention: [tirFlag] });

    await expect.element(page.getByTestId("flag-trigger")).toBeVisible();
    expect(page.getByTestId("flag-trigger").elements()).toHaveLength(1);
    expect(page.getByTestId("attention-flags").elements()).toHaveLength(0);
    expect(rowOf("person0").innerText).not.toContain("43.6%");
  });

  it("lists the flags in a tooltip on hover", async () => {
    await renderNow({ attention: [tirFlag, belowFlag] });

    await page.getByTestId("flag-trigger").hover();

    const tooltip = page.getByTestId("row-disclosure-tooltip");
    await expect.element(tooltip).toBeVisible();
    const items = tooltip.element().querySelectorAll("li");
    expect(items).toHaveLength(2);
    expect(textOf(items[0])).toBe("TIR 43.6% (14 days). Rule: below 50%");
    expect(textOf(items[1])).toBe(
      "Below 70 6.5% (14 days). Your rule: above 4% Hazard Limited data: sensor worn 40% of the time"
    );
    expect(items[1].querySelector('[data-slot="badge"]')?.textContent?.trim()).toBe("Hazard");
    expect(items[1].querySelector('[data-testid="flag-limited"]')).not.toBeNull();
    expect(items[0].querySelector('[data-testid="flag-limited"]')).toBeNull();
  });

  it("lists the flags in a tooltip on keyboard focus", async () => {
    await renderNow({ attention: [tirFlag] });
    await expect.element(page.getByTestId("flag-trigger")).toBeVisible();

    page.getByTestId("person-row").first().element().focus();
    await userEvent.keyboard("{Tab}");

    expect(document.activeElement).toBe(page.getByTestId("flag-trigger").element());
    await expect.element(page.getByTestId("row-disclosure-tooltip")).toBeVisible();
  });

  it.each(["click", "Enter"])(
    "lists the flags in a popover on %s and does not open the person",
    async (how) => {
      const onSelect = await renderNow({ attention: [tirFlag, belowFlag] });
      const trigger = page.getByTestId("flag-trigger");
      await expect.element(trigger).toBeVisible();

      if (how === "click") {
        await trigger.click();
      } else {
        trigger.element().focus();
        await userEvent.keyboard("{Enter}");
      }

      const popover = page.getByTestId("row-disclosure-popover");
      await expect.element(popover).toBeVisible();
      expect(popover.element().getAttribute("role")).toBe("dialog");
      expect(popover.element().getAttribute("aria-label")).toBe("2 flags");
      expect(trigger.element().querySelector('[data-testid="row-disclosure-open"]')).not.toBeNull();
      expect(popover.element().querySelectorAll("li")).toHaveLength(2);
      expect(trigger.element().getAttribute("aria-expanded")).toBe("true");
      await expect
        .poll(() => page.getByTestId("row-disclosure-tooltip").elements())
        .toHaveLength(0);
      expect(onSelect).not.toHaveBeenCalled();
    }
  );

  it("sits beside the name, above the row's link, and leaves the name as the link", async () => {
    const onSelect = await renderNow({ attention: [tirFlag] });
    const trigger = page.getByTestId("flag-trigger").element();
    const name = rowOf("person0").querySelector("p")!;
    await expect.element(page.getByTestId("flag-trigger")).toBeVisible();

    expect(trigger.closest("a")).toBeNull();
    expect(name.closest("a")).not.toBeNull();
    const box = trigger.getBoundingClientRect();
    const nameBox = name.getBoundingClientRect();
    expect(box.left).toBeGreaterThanOrEqual(nameBox.right);
    expect(
      Math.abs(box.top + box.height / 2 - (nameBox.top + nameBox.height / 2))
    ).toBeLessThanOrEqual(1);
    await untilAClickOn(trigger, trigger);

    await page.getByTestId("person-row").first().click();
    expect(onSelect).toHaveBeenCalledTimes(1);
  });

  it("keeps the live reasons as text under the name, and a click on them opens the person", async () => {
    const onSelect = await renderNow({
      attention: [
        {
          kind: TenantOverviewAttentionKind.NoRecentReading,
          level: NotificationUrgency.Warn,
          minutesSinceReading: 23 * 60,
        },
        tirFlag,
      ],
    });

    const reason = page.getByText("No data for 23 h");
    await expect.element(reason).toBeVisible();
    await untilAClickOn(reason.element(), page.getByTestId("person-row").first().element());
    await reason.click({ force: true });

    expect(onSelect).toHaveBeenCalledTimes(1);
  });

  it("keeps a row with a flag as tall as a row with none", async () => {
    await renderNow({ attention: [tirFlag] });
    await expect.element(page.getByTestId("flag-trigger")).toBeVisible();

    expect(rowOf("person0").getBoundingClientRect().height).toBe(
      rowOf("person1").getBoundingClientRect().height
    );
  });
});

describe("A row's active alerts", () => {
  it("shows one alert as a warning icon in its severity colour, named by the alert", async () => {
    await renderNow({
      activeAlertCount: 1,
      attention: [alertReason(NotificationUrgency.Hazard, ["High"])],
    });

    const trigger = page.getByRole("button", { name: "Alert: High", exact: true });
    await expect.element(trigger).toBeVisible();
    await expect.element(trigger).toHaveAccessibleDescription("1 active alert. Level: Hazard.");
    expect(trigger.element().querySelector("svg.lucide-triangle-alert")).not.toBeNull();
    expect(alertTone(trigger.element())).toContain("text-severity-hazard");
    expect(page.getByTestId("alert-count").elements()).toHaveLength(0);
    expect(trigger.element().closest('[role="cell"]')).not.toBeNull();
  });

  it("does not repeat the alert as text under the name", async () => {
    await renderNow({
      activeAlertCount: 1,
      attention: [alertReason(NotificationUrgency.Hazard, ["High"])],
    });

    await expect.element(page.getByTestId("alert-badge")).toBeVisible();
    expect(page.getByTestId("attention-reasons").elements()).toHaveLength(0);
    expect(rowOf("person0").querySelector('[role="rowheader"]')?.textContent).not.toContain("High");
  });

  it("puts the count first for more than one alert and names each in the tooltip, with the highest level", async () => {
    await renderNow({
      activeAlertCount: 2,
      attention: [alertReason(NotificationUrgency.Urgent, ["Urgent low", "Signal loss"])],
    });

    const trigger = page.getByRole("button", {
      name: "Alerts: Urgent low, Signal loss",
      exact: true,
    });
    await expect.element(trigger).toBeVisible();
    expect(textOf(trigger.element())).toBe("2");
    expect(alertTone(trigger.element())).toContain("text-severity-urgent");
    expect(trigger.element().querySelector('[data-testid="alert-count"]')?.className).toContain(
      "text-severity-urgent"
    );

    await trigger.hover();
    const tooltip = page.getByTestId("row-disclosure-tooltip");
    await expect.element(tooltip).toBeVisible();
    const list = tooltip.element().querySelector('[data-testid="alert-list"]')!;
    expect([...list.querySelectorAll("li")].map((item) => item.textContent?.trim())).toEqual([
      "Urgent low",
      "Signal loss",
    ]);
    expect(list.querySelector("p")?.textContent).toBe("2 active alerts");
    expect(list.lastElementChild?.textContent).toBe("Highest level: Urgent");
  });

  it("names the alerts in a popover on a click, and does not open the person", async () => {
    const onSelect = await renderNow({
      activeAlertCount: 1,
      attention: [alertReason(NotificationUrgency.Warn, ["Signal loss"])],
    });

    await page.getByTestId("alert-badge").click();

    const popover = page.getByTestId("row-disclosure-popover");
    await expect.element(popover).toBeVisible();
    expect(textOf(popover.element())).toBe("1 active alert Signal loss Level: Warning");
    expect(onSelect).not.toHaveBeenCalled();
  });

  it("counts the alerts when the API names none, in a neutral colour with no level", async () => {
    await renderNow({ activeAlertCount: 3 });

    const trigger = page.getByRole("button", { name: "3 active alerts", exact: true });
    await expect.element(trigger).toBeVisible();
    await expect.element(trigger).toHaveAccessibleDescription("3 active alerts.");
    expect(trigger.element().className).toContain("text-muted-foreground");
    expect(alertTone(trigger.element())).not.toMatch(/severity/);
  });

  it("shows the alerts beside the name in the Review lens, which has no column for them", async () => {
    await renderReview({
      activeAlertCount: 1,
      attention: [alertReason(NotificationUrgency.Info, ["High"]), tirFlag],
    });

    const trigger = page.getByRole("button", { name: "Alert: High", exact: true });
    await expect.element(trigger).toBeVisible();
    expect(trigger.element().closest('[role="rowheader"]')).not.toBeNull();
    expect(alertTone(trigger.element())).toContain("text-severity-info");
    const flag = page.getByTestId("flag-trigger").element().getBoundingClientRect();
    expect(trigger.element().getBoundingClientRect().left).toBeGreaterThanOrEqual(flag.right);
    expect(page.getByTestId("attention-reasons").elements()).toHaveLength(0);
  });

  it("shows no lock beside the name in the Review lens when the alerts are not readable", async () => {
    await renderReview({ activeAlertCount: undefined });

    await expect.element(page.getByTestId("review-row").first()).toBeVisible();
    expect(
      page.getByTitle("You do not have access to this person's alerts").elements()
    ).toHaveLength(0);
  });
});

describe("The time in ranges bar", () => {
  const BANDS = [
    "Very high, above 250: 10.0%",
    "High, above 180 to 250: 24.0%",
    "In range, 70 to 180: 62.0%",
    "Tight range: 40.0%",
    "Low, 54 to below 70: 3.0%",
    "Very low, below 54: 1.0%",
  ];

  async function tooltipLines(target: "review-bar" | "review-ranges-group" = "review-bar") {
    await page.getByTestId(target).first().hover({ force: true });
    const tooltip = page.getByTestId("review-bar-tooltip");
    await expect.element(tooltip).toBeVisible();
    return [...tooltip.element().querySelectorAll("li")].map((item) => textOf(item));
  }

  it("lists every band with its range and figure in a tooltip, highest first", async () => {
    await renderReview({});
    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();

    expect(await tooltipLines()).toEqual(BANDS);
    const tooltip = page.getByTestId("review-bar-tooltip").element();
    const swatches = [...tooltip.querySelectorAll("li > span[aria-hidden='true']")].map(
      (swatch) => swatch.className
    );
    expect(swatches).toHaveLength(6);
    expect(swatches[2]).toContain("bg-glucose-in-range");
    expect(swatches[3]).toContain("bg-glucose-tight-range");
    for (const swatch of tooltip.querySelectorAll("li > span[aria-hidden='true']")) {
      expect(getComputedStyle(swatch).backgroundColor).not.toBe("rgba(0, 0, 0, 0)");
    }
    expect(tooltip.textContent).not.toContain("Limited data");
  });

  it("states a band under 1% to one place, not as 0%, and no tight range the API does not give", async () => {
    await renderReview(
      {},
      {
        timeInRange: {
          veryLow: 0.4,
          low: 3,
          target: 62.6,
          tightTarget: undefined,
          high: 24,
          veryHigh: 10,
        },
      }
    );
    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();

    const lines = await tooltipLines();

    expect(lines).toHaveLength(5);
    expect(lines.at(-1)).toBe("Very low, below 54: 0.4%");
    expect(lines.some((line) => line?.startsWith("Tight range"))).toBe(false);
  });

  it("shows the tooltip while the row's link has keyboard focus, and Escape closes it", async () => {
    await renderReview({});
    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();
    await page.getByRole("columnheader", { name: "Person" }).hover();

    await userEvent.keyboard("{Tab}");

    const link = page.getByTestId("person-row").first().element();
    expect(document.activeElement).toBe(link);
    const tooltip = page.getByTestId("review-bar-tooltip");
    await expect.element(tooltip).toBeVisible();
    expect([...tooltip.element().querySelectorAll("li")].map((item) => textOf(item))).toEqual(
      BANDS
    );

    await userEvent.keyboard("{Escape}");

    await expect.poll(() => page.getByTestId("review-bar-tooltip").elements()).toHaveLength(0);
    expect(document.activeElement).toBe(link);
  });

  it("moves the tooltip with the keyboard focus, one row at a time", async () => {
    await renderReview({});
    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();
    await page.getByRole("columnheader", { name: "Person" }).hover();

    await userEvent.keyboard("{Tab}");
    await expect.element(page.getByTestId("review-bar-tooltip")).toBeVisible();
    await userEvent.keyboard("{Tab}");

    expect(document.activeElement).toBe(page.getByTestId("person-row").nth(1).element());
    await expect.poll(() => page.getByTestId("review-bar-tooltip").elements()).toHaveLength(1);
  });

  it("shows the tooltip from the figure beside the bar too", async () => {
    await renderReview({});
    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();
    const figure = page.getByTestId("review-ranges-group").first().element().querySelector("span")!;

    await userEvent.hover(figure);

    await expect.element(page.getByTestId("review-bar-tooltip")).toBeVisible();
  });

  it("says limited data in the tooltip of a period that is not reliable", async () => {
    await renderReview({}, { reliability: { meetsReliabilityCriteria: false, daysOfData: 3 } });
    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();

    await tooltipLines();

    expect(page.getByTestId("review-bar-tooltip").element().querySelector("p")?.textContent).toBe(
      "Limited data"
    );
  });

  it("keeps the bar's name and adds no tab stop", async () => {
    await renderReview({});
    const bar = page.getByTestId("review-bar").first();
    await expect.element(bar).toBeVisible();

    expect(bar.element().getAttribute("role")).toBe("img");
    expect(bar.element().getAttribute("aria-label")).toBe(
      "Very low 1%, low 3%, in range 62%, high 24%, very high 10%"
    );
    expect(page.getByTestId("review-ranges-group").first().element().tabIndex).toBe(-1);
  });

  it("leaves a modified click on the bar to the person's link, which opens a new tab", async () => {
    const onSelect = await renderReview({});
    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();
    const seen: { type: string; ctrlKey: boolean; button: number }[] = [];
    const link = page.getByTestId("person-row").first().element();
    for (const type of ["click", "auxclick"]) {
      link.addEventListener(type, (event) => {
        const mouse = event as MouseEvent;
        seen.push({ type, ctrlKey: mouse.ctrlKey, button: mouse.button });
        event.preventDefault();
      });
    }
    const group = page.getByTestId("review-ranges-group").first().element();

    group.dispatchEvent(
      new MouseEvent("click", { bubbles: true, cancelable: true, ctrlKey: true })
    );
    group.dispatchEvent(new MouseEvent("auxclick", { bubbles: true, cancelable: true, button: 1 }));

    expect(seen).toEqual([
      { type: "click", ctrlKey: true, button: 0 },
      { type: "auxclick", ctrlKey: false, button: 1 },
    ]);
    expect(onSelect).not.toHaveBeenCalled();
  });

  it("opens the person on a click on the bar or its figure", async () => {
    const onSelect = await renderReview({});
    const bar = page.getByTestId("review-bar").first();
    await expect.element(bar).toBeVisible();
    await untilAClickOn(bar.element(), page.getByTestId("review-ranges-group").first().element());

    await bar.click({ force: true });

    expect(onSelect).toHaveBeenCalledTimes(1);
    expect(onSelect.mock.calls[0][0].slug).toBe("person0");
  });

  describe("in mmol/L", () => {
    beforeEach(() => {
      glucoseUnits.current = "mmol";
    });
    afterEach(() => {
      glucoseUnits.current = "mg/dl";
    });

    it("gives the ranges in the viewer's unit, each to one place", async () => {
      await renderReview({});
      await expect.element(page.getByTestId("review-bar").first()).toBeVisible();

      expect(await tooltipLines()).toEqual([
        "Very high, above 13.9: 10.0%",
        "High, above 10.0 to 13.9: 24.0%",
        "In range, 3.9 to 10.0: 62.0%",
        "Tight range: 40.0%",
        "Low, 3.0 to below 3.9: 3.0%",
        "Very low, below 3.0: 1.0%",
      ]);
    });
  });

  it("names the bands without a range when the review gives no edges", async () => {
    const people = crowd({});
    const state = review(people, { thresholds: undefined });
    if (state.status !== "ready") throw new Error("not ready");
    await render(PeopleRoster, {
      props: {
        people,
        review: { ...state, response: { ...state.response, thresholds: undefined } },
      },
    });
    await expect.element(page.getByTestId("review-bar").first()).toBeVisible();

    expect(await tooltipLines()).toEqual([
      "Very high: 10.0%",
      "High: 24.0%",
      "In range: 62.0%",
      "Tight range: 40.0%",
      "Low: 3.0%",
      "Very low: 1.0%",
    ]);
  });
});

describe("Review row alignment", () => {
  function boxOf(slug: string, testId: string) {
    return rowOf(slug).querySelector(`[data-testid="${testId}"]`)!.getBoundingClientRect();
  }

  it.each([700, 1000, 1440])(
    "starts the bar at the same x with the same width in a flagged, a limited and a plain row at %ipx",
    async (width) => {
      await page.viewport(width, 900);
      const people = [
        makePerson({
          slug: "person0",
          activeAlertCount: 2,
          attention: [
            tirFlag,
            belowFlag,
            alertReason(NotificationUrgency.Hazard, ["High", "Signal loss"]),
          ],
        }),
        makePerson({ slug: "person1" }),
        makePerson({ slug: "person2" }),
        makePerson({ slug: "person3" }),
        makePerson({ slug: "person4" }),
      ];
      const entries = people.map((person, i) =>
        makeReviewEntry(person, {
          statistics: makeStatistics(
            i === 0
              ? { timeInRange: { ...makeStatistics().timeInRange, target: 100 } }
              : i === 2
                ? {
                    cgmActivePercent: 55,
                    lowWear: true,
                    reliability: { meetsReliabilityCriteria: false, daysOfData: 3 },
                  }
                : i === 3
                  ? { timeInRange: { ...makeStatistics().timeInRange, target: 4 } }
                  : {}
          ),
        })
      );
      await render(PeopleRoster, {
        props: {
          people,
          review: { status: "ready", response: makeReview(entries), days: 14, refreshing: false },
        },
      });
      await expect.element(page.getByTestId("flag-trigger")).toBeVisible();
      expect(rowOf("person0").querySelector('[data-testid="flag-mark"]')).toBeNull();

      const plain = boxOf("person1", "review-bar");
      expect(plain.width).toBeGreaterThan(40);
      for (const slug of ["person0", "person2", "person3"]) {
        const bar = boxOf(slug, "review-bar");
        expect(bar.left, slug).toBe(plain.left);
        expect(bar.width, slug).toBe(plain.width);
      }
      for (const testId of [
        "review-below",
        "review-change",
        "review-gmi",
        "review-cv",
        "review-wear",
      ]) {
        const right = boxOf("person1", testId).right;
        for (const slug of ["person0", "person2", "person3"]) {
          expect(boxOf(slug, testId).right, `${slug} ${testId}`).toBe(right);
        }
      }
    }
  );
});

describe("Review row wrap at 390px", () => {
  it("puts the change and the wear on one last line in every row, whatever the widths of the figures", async () => {
    await page.viewport(390, 900);
    const people = [
      makePerson({ slug: "person0", attention: [tirFlag] }),
      makePerson({ slug: "person1" }),
      makePerson({ slug: "person2" }),
      makePerson({ slug: "person3" }),
      makePerson({ slug: "person4" }),
    ];
    const base = makeStatistics().timeInRange!;
    const each: Partial<TenantReviewStatistics>[] = [
      {},
      { cgmActivePercent: 62, lowWear: true, timeInRange: { ...base, target: 7 } },
      {
        cgmActivePercent: 40,
        lowWear: true,
        reliability: { meetsReliabilityCriteria: false, daysOfData: 3 },
      },
      { timeInRangeChange: undefined, timeInRange: { ...base, target: 100 } },
      { timeInRangeChange: 0.4, cgmActivePercent: 100 },
    ];
    const entries = people.map((person, i) =>
      makeReviewEntry(person, { statistics: makeStatistics(each[i]) })
    );
    await render(PeopleRoster, {
      props: {
        people,
        review: { status: "ready", response: makeReview(entries), days: 14, refreshing: false },
      },
    });
    await expect.element(page.getByTestId("review-wear").first()).toBeVisible();

    for (const row of page.getByTestId("review-row").elements()) {
      const slug = row.getAttribute("data-row")!;
      const box = (testId: string) =>
        row.querySelector(`[data-testid="${testId}"]`)!.getBoundingClientRect();
      const changeCell = [...row.querySelectorAll('[role="cell"]')].find((cell) =>
        cell.className.includes("basis-1/2")
      )!;
      expect(changeCell, slug).toBeDefined();
      const wear = box("review-wear");
      const firstLineBottom = Math.max(box("review-ranges").bottom, box("review-below").bottom);
      expect(changeCell.getBoundingClientRect().top, slug).toBeGreaterThanOrEqual(firstLineBottom);
      expect(wear.top, slug).toBeGreaterThanOrEqual(firstLineBottom);
      expect(changeCell.getBoundingClientRect().bottom, slug).toBeGreaterThan(wear.top);
      expect(Math.abs(box("review-ranges").top - box("review-below").top), slug).toBeLessThan(12);
      expect(row.scrollWidth, slug).toBeLessThanOrEqual(row.clientWidth);
    }
  });
});

describe("The sensor wear column", () => {
  it("shows the wear in every row, muted, with no mark when the sensor was worn enough", async () => {
    await renderReview({});
    await expect.element(page.getByTestId("review-wear").first()).toBeVisible();

    const wear = rowOf("person0").querySelector<HTMLElement>('[data-testid="review-wear"]')!;
    expect(textOf(wear)).toBe("Sensor wear 91%");
    expect(wear.className).toContain("text-muted-foreground");
    expect(wear.className).not.toContain("font-medium");
    expect(wear.querySelector('[data-testid="review-limited"]')).toBeNull();
  });

  it("gives a low wear the emphasis and the limited-data mark, with its tooltip", async () => {
    await renderReview({}, { cgmActivePercent: 55, lowWear: true });
    await expect.element(page.getByTestId("review-wear").first()).toBeVisible();

    const wear = rowOf("person0").querySelector<HTMLElement>('[data-testid="review-wear"]')!;
    expect(textOf(wear)).toBe("Sensor wear Limited data 55%");
    expect(wear.className).toContain("font-medium");
    expect(wear.className).not.toMatch(/(^| )text-muted-foreground/);
    const mark = wear.querySelector<HTMLElement>('[data-testid="review-limited"]')!;
    expect(mark.querySelector(".lucide-circle-dashed")).not.toBeNull();
    expect(mark.hasAttribute("title")).toBe(false);
    expect(
      rowOf("person1").querySelector('[data-testid="review-wear"] [data-testid="review-limited"]')
    ).toBeNull();

    await userEvent.hover(mark);
    await expect
      .element(page.getByTestId("review-limited-tooltip"))
      .toMatchTextContent("Limited data");
  });

  it("states a missing wear as no figure", async () => {
    await renderReview({}, { cgmActivePercent: undefined });
    await expect.element(page.getByTestId("review-wear").first()).toBeVisible();

    expect(
      rowOf("person0").querySelector('[data-testid="review-wear"] [aria-label="No figure"]')
    ).not.toBeNull();
  });

  it("names the column Sensor wear and sorts by it", async () => {
    const onSort = vi.fn();
    const people = crowd({});
    await render(PeopleRoster, { props: { people, review: review(people), onSort } });

    const heading = page.getByRole("columnheader", { name: /^Sensor wear/ });
    await expect.element(heading).toBeVisible();
    const cell = rowOf("person0")
      .querySelector('[data-testid="review-wear"]')!
      .getBoundingClientRect();
    const box = heading.element().getBoundingClientRect();
    expect(box.left).toBeGreaterThanOrEqual(cell.left - 1);
    expect(box.right).toBeLessThanOrEqual(cell.right + 1);
    expect(heading.element().scrollWidth).toBeLessThanOrEqual(heading.element().clientWidth);

    await page.getByRole("button", { name: "Sensor wear, limited data under 70%" }).click();
    expect(onSort).toHaveBeenCalledTimes(1);
    expect(onSort.mock.calls[0][0].column).toBe("Wear");
  });
});
