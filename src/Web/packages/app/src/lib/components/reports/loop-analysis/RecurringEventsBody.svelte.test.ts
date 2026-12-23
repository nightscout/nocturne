import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import {
  LoopAnalysisSeries,
  RecurringEventKind,
  RecurringEventNotCheckedReason,
  RecurringEventsWithheldReason,
  TimeZoneUnavailableReason,
  type RecurringEventResult,
  type RecurringEventsReport,
} from "#lib/api/index.js";
import WithTooltipProvider from "#lib/test-stubs/WithTooltipProvider.test-stub.svelte";
import RecurringEventsBody from "./RecurringEventsBody.svelte";
import {
  recurringEventsRange,
  recurringEventsResponse,
  WITHHELD_RECURRING_EVENTS,
} from "./recurring-events.test-fixtures";

const show = (response: RecurringEventsReport) =>
  render(WithTooltipProvider, {
    props: { component: RecurringEventsBody, componentProps: { response } },
  });

const card = (name: string) => page.getByRole("article", { name });
const section = (name: string) => page.getByRole("region", { name });

/** The fixture's range with one rule's result changed. */
function withEvent(kind: RecurringEventKind, overrides: Partial<RecurringEventResult>) {
  const range = recurringEventsRange();
  range.events = (range.events ?? []).map((e) => (e.kind === kind ? { ...e, ...overrides } : e));
  return range;
}

describe("RecurringEventsBody", () => {
  it("puts each rule under found, not found or not checked", async () => {
    await show(recurringEventsResponse());

    await expect.element(card("Low after a dose")).toMatchTextContent("3 times, 3.00 each week");
    await expect.element(card("Long high")).toMatchTextContent("2 times, 2.00 each week");
    const notFound = section("Not found in this range");
    for (const name of [
      "Low at night",
      "Rise in the early morning",
      "Rise after a meal",
      "Late rise after a meal",
      "Rise with no carbs logged",
    ])
      await expect.element(notFound.getByText(name, { exact: true })).toBeVisible();
    await expect
      .element(section("Not checked").getByText("Fast decrease during exercise", { exact: true }))
      .toBeVisible();
    await expect
      .element(section("Not checked").getByText("There are no CGM readings in the analyzed time."))
      .toBeVisible();
  });

  it("states the coverage and how meals are logged", async () => {
    await show(recurringEventsResponse());

    await expect
      .element(page.getByText("CGM readings cover 94% of the analyzed time."))
      .toBeVisible();
    await expect
      .element(page.getByText(/^Only some meals are logged with carbs in this range\./))
      .toBeVisible();
  });

  it("states each card's breakdown and links its events to Day in review", async () => {
    await show(recurringEventsResponse());

    const lows = card("Low after a dose");
    await expect.element(lows.getByText("2 of 3 came after a correction bolus.")).toBeVisible();
    await expect.element(lows.getByText("1 of 3 came after a meal bolus.")).toBeVisible();
    const links = lows.getByRole("link");
    await expect
      .element(links.first())
      .toHaveAttribute("href", "/reports/day-in-review?date=2026-06-15&time=22:00");
    expect(links.elements()).toHaveLength(3);
    await expect
      .element(lows.getByRole("heading", { name: "The 3 most recent events" }))
      .toBeVisible();
  });

  it("counts one event in the singular", async () => {
    const one = withEvent(RecurringEventKind.LongHigh, {
      count: 1,
      perWeek: 1,
      occurrences: recurringEventsRange().events![1].occurrences!.slice(0, 1),
    });
    await show(recurringEventsResponse({ primary: one }));

    await expect.element(card("Long high")).toMatchTextContent("1 time, 1.00 each week");
    await expect
      .element(card("Long high").getByRole("heading", { name: "The most recent event" }))
      .toBeVisible();
  });

  it("marks the meal rules that count only the logged meals", async () => {
    await show(recurringEventsResponse());

    const notFound = section("Not found in this range");
    expect(
      notFound
        .getByText(
          "Only some meals are logged with carbs. The report checked only the logged meals."
        )
        .elements()
    ).toHaveLength(2);
  });

  it.each([
    [RecurringEventNotCheckedReason.NoGlucose, "There are no CGM readings in the analyzed time."],
    [
      RecurringEventNotCheckedReason.MealsNotLogged,
      "This rule starts from a logged meal, and meals are not logged with carbs in this range.",
    ],
    [
      RecurringEventNotCheckedReason.TooLittleAnalysedTime,
      "This rule starts from a logged meal. The analyzed time is too short to find how meals are logged.",
    ],
    [
      RecurringEventNotCheckedReason.ExerciseMasked,
      "The filters remove part of the time of each exercise session, so the report did not check this rule.",
    ],
  ])("says why a rule is not checked for %s", async (reason, text) => {
    await show(
      recurringEventsResponse({
        primary: withEvent(RecurringEventKind.DropDuringExercise, { notCheckedReason: reason }),
      })
    );

    await expect.element(section("Not checked").getByText(text)).toBeVisible();
  });

  it("says how many exercise sessions the filters kept from the check", async () => {
    const range = withEvent(RecurringEventKind.DropDuringExercise, {
      notCheckedReason: undefined,
      count: 0,
      perWeek: 0,
      exerciseSessionsChecked: 12,
      exerciseSessionsNotChecked: 2,
    });
    await show(recurringEventsResponse({ primary: range }));

    await expect
      .element(
        section("Not found in this range").getByText(
          "Of 14 exercise sessions, 2 are not checked because the filters remove part of their time."
        )
      )
      .toBeVisible();
  });

  it("shows the count and the rate as one phrase", async () => {
    await show(recurringEventsResponse());

    await expect
      .element(card("Low after a dose").getByText("3 times, 3.00 each week", { exact: true }))
      .toBeVisible();
  });

  it("shows the compared range's count on every rule, found, not found or not checked", async () => {
    const comparison = withEvent(RecurringEventKind.OvernightLow, {
      count: 2,
      perWeek: 2,
      byHour: Array.from({ length: 24 }, (_, h) => (h === 3 ? 2 : 0)),
    });
    await show(recurringEventsResponse({ comparison }));

    await expect
      .element(card("Low after a dose").getByText("Compared range: 3 times, 3.00 each week."))
      .toBeVisible();
    await expect
      .element(
        section("Not found in this range").getByText("Compared range: 2 times, 2.00 each week.")
      )
      .toBeVisible();
    await expect
      .element(section("Not checked").getByText("Compared range: not checked."))
      .toBeVisible();
  });

  it("shows no compared counts without a compared range", async () => {
    await show(recurringEventsResponse());

    await expect.element(card("Low after a dose")).toBeVisible();
    expect(page.getByText(/^Compared range:/).elements()).toHaveLength(0);
  });

  it("says site days need access to devices, and does not promise them, when they are withheld", async () => {
    await show(
      recurringEventsResponse({ withheldSeries: [LoopAnalysisSeries.RecurringEventSiteDays] })
    );

    const highs = card("Long high");
    await expect
      .element(highs.getByText("The site day of each high needs access to devices."))
      .toBeVisible();
    await expect
      .element(highs.getByText(/^A high is glucose above/))
      .not.toMatchTextContent(/site/i);
  });

  it("states the site day rule when site days are shown", async () => {
    await show(recurringEventsResponse());

    expect(
      card("Long high").getByText("The site day of each high needs access to devices.").elements()
    ).toHaveLength(0);
    await expect
      .element(card("Long high").getByText(/^A high is glucose above/))
      .toMatchTextContent(/Day 1 of a site/);
  });

  it("charts each found rule by hour of the day", async () => {
    await show(recurringEventsResponse());

    await expect
      .element(page.getByRole("slider", { name: "Low after a dose by hour of the day" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("slider", { name: "Long high by hour of the day" }))
      .toBeVisible();
  });

  it("shows nothing but the reason when the caller's access does not include the data", async () => {
    await show(recurringEventsResponse(WITHHELD_RECURRING_EVENTS));

    await expect
      .element(page.getByText("Your access does not include the data for this page"))
      .toBeVisible();
    expect(page.getByRole("article").elements()).toHaveLength(0);
  });

  it("shows nothing but the reason for a history-clamped caller", async () => {
    await show(
      recurringEventsResponse({
        withheldReason: RecurringEventsWithheldReason.HistoryClamped,
        primary: undefined,
      })
    );

    await expect
      .element(page.getByText("This page needs more than the last 24 hours"))
      .toBeVisible();
    expect(page.getByRole("article").elements()).toHaveLength(0);
  });

  it("asks for a time zone when there is none", async () => {
    await show(
      recurringEventsResponse({
        timeZoneUnavailableReason: TimeZoneUnavailableReason.NotConfigured,
      })
    );

    await expect.element(page.getByText("This report needs a time zone")).toBeVisible();
  });
});
