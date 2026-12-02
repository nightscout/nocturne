import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import {
  TenantOverviewGoalsState,
  type TenantOverviewItem,
  type TenantOverviewResponse,
  type TenantReviewResponse,
} from "@nocturne/api-client";
import { makeGoal } from "#lib/components/goals/goal-fixtures.js";
import { makePerson, makeReview, makeReviewEntry } from "./people-fixtures.js";

const reads = $state<{
  overviews: Record<string, TenantOverviewResponse | undefined>;
  reviews: Record<string, TenantReviewResponse | undefined>;
}>({ overviews: {}, reviews: {} });

/**
 * What a read of the overview answers, by whether it asks for goals and the
 * search it holds.
 */
const overviewAt = (goals: boolean, search = "") =>
  `${goals ? "goals" : "plain"}:${search}`;

const nav = vi.hoisted(() => ({
  afterNavigate: () => {},
  address: new URL("http://localhost/"),
}));

vi.mock("$app/navigation", () => ({
  goto: async () => {},
  replaceState: (url: string | URL) => {
    nav.address = new URL(url, nav.address.href);
  },
  afterNavigate: (callback: () => void) => {
    nav.afterNavigate = callback;
  },
}));

vi.mock("#lib/utils/refresh-on-return.svelte.js", () => ({
  refreshOnVisible: () => {},
}));

vi.mock(
  "#lib/websocket/websocket-client.svelte.js",
  () => import("./people-socket-fixture.svelte.js")
);

vi.mock("#lib/api/generated/myTenants.generated.remote.js", () => ({
  getPersonReview: () => ({
    current: undefined,
    error: undefined,
    loading: true,
    refresh: async () => {},
  }),
  getGroups: () => ({
    current: [],
    error: undefined,
    loading: false,
    refresh: async () => {},
  }),
  getPerson: () => ({
    current: undefined,
    error: undefined,
    loading: true,
    refresh: async () => {},
  }),
  getOverview: (args: { goals?: boolean; query?: { search?: string } }) => ({
    get current() {
      return reads.overviews[overviewAt(!!args.goals, args.query?.search)];
    },
    error: undefined,
    loading: false,
    refresh: async () => {},
  }),
  getReview: (args: { query?: { search?: string } }) => ({
    get current() {
      return reads.reviews[args.query?.search ?? ""];
    },
    error: undefined,
    loading: false,
    refresh: async () => {},
  }),
}));

import PeoplePage from "./PeoplePage.svelte";

const SLUGS = ["amy", "ben", "cat", "dan", "eve"];

function crowd(goals?: TenantOverviewItem["goals"]) {
  return SLUGS.map((slug) => makePerson({ slug, goals }));
}

const judged: TenantOverviewItem["goals"] = {
  state: TenantOverviewGoalsState.Judged,
  goals: [
    makeGoal({ id: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa" }),
    makeGoal({ id: "cccccccc-cccc-4ccc-8ccc-cccccccccccc" }),
  ],
  met: 1,
  judged: 2,
  notJudged: 0,
};

const goalCells = () => page.getByTestId("goals-count");

async function openReviewThenShowGoals() {
  pageState.url = new URL("http://localhost/?lens=review");
  nav.address = new URL(pageState.url.href);
  render(PeoplePage);
  await expect.element(page.getByTestId("review-row").first()).toBeVisible();
  expect(goalCells().elements()).toHaveLength(0);

  pageState.url = new URL(
    "http://localhost/?lens=review&cols=time-in-ranges.goals"
  );
  nav.afterNavigate();
}

const reviewOf = (people: TenantOverviewItem[]) =>
  makeReview(people.map((person) => makeReviewEntry(person)));

beforeEach(async () => {
  await page.viewport(1100, 900);
  pageState.data = { baseDomain: "example.com" };
  reads.overviews = { [overviewAt(false)]: { tenants: crowd() } };
  reads.reviews = { "": reviewOf(crowd()) };
});

describe("the Goals column of the Review lens", () => {
  it("loads each person's goals until the read that asks for them answers, then counts them", async () => {
    await openReviewThenShowGoals();

    await expect
      .element(goalCells().first())
      .toHaveAttribute("data-kind", "loading");
    expect(
      goalCells()
        .elements()
        .map((cell) => cell.getAttribute("data-kind"))
    ).toEqual(SLUGS.map(() => "loading"));

    reads.overviews[overviewAt(true)] = { tenants: crowd(judged) };

    await expect
      .element(goalCells().first())
      .toHaveAttribute("data-kind", "counted");
    expect(
      goalCells()
        .elements()
        .map((cell) => cell.textContent?.trim())
    ).toEqual(SLUGS.map(() => "1 of 2"));
  });

  it("keeps the counts on screen while a changed search is read again", async () => {
    await openReviewThenShowGoals();
    reads.overviews[overviewAt(true)] = { tenants: crowd(judged) };
    await expect
      .element(goalCells().first())
      .toHaveAttribute("data-kind", "counted");

    pageState.url = new URL(
      "http://localhost/?lens=review&cols=time-in-ranges.goals&q=am"
    );
    nav.afterNavigate();

    await expect
      .element(page.getByTestId("people-list"))
      .toHaveAttribute("aria-busy", "true");
    expect(
      goalCells()
        .elements()
        .map((cell) => cell.getAttribute("data-kind"))
    ).toEqual(SLUGS.map(() => "counted"));
  });

  it("loads the goals of the rows still shown while the review that orders the new answer is read", async () => {
    const sorted = "http://localhost/?lens=review&sort=gmi.asc";
    pageState.url = new URL(sorted);
    nav.address = new URL(pageState.url.href);
    reads.overviews[overviewAt(false)] = { tenants: crowd() };
    reads.reviews[""] = reviewOf(crowd());
    render(PeoplePage);
    await expect.element(page.getByTestId("review-row").first()).toBeVisible();

    reads.overviews[overviewAt(true, "am")] = { tenants: crowd(judged) };
    pageState.url = new URL(`${sorted}&q=am&cols=time-in-ranges.goals`);
    nav.afterNavigate();

    await expect
      .element(page.getByTestId("people-list"))
      .toHaveAttribute("aria-busy", "true");
    await expect
      .element(goalCells().first())
      .toHaveAttribute("data-kind", "loading");
    expect(
      goalCells()
        .elements()
        .map((cell) => cell.getAttribute("data-kind"))
    ).toEqual(SLUGS.map(() => "loading"));

    reads.reviews["am"] = reviewOf(crowd());

    await expect
      .element(goalCells().first())
      .toHaveAttribute("data-kind", "counted");
  });

  it("states no goals for a reader the API gives none, once the read has answered", async () => {
    await openReviewThenShowGoals();
    await expect
      .element(goalCells().first())
      .toHaveAttribute("data-kind", "loading");

    reads.overviews[overviewAt(true)] = { tenants: crowd() };

    await expect
      .element(goalCells().first())
      .toHaveAttribute("data-kind", "absent");
    expect(
      goalCells()
        .elements()
        .map((cell) => cell.getAttribute("data-kind"))
    ).toEqual(SLUGS.map(() => "absent"));
  });
});
