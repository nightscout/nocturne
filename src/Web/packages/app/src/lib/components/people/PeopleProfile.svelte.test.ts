import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import type { TenantOverviewItem, TenantReviewResponse } from "@nocturne/api-client";
import {
  makeDetail,
  makeHourlyProfile,
  makePerson,
  makeReview,
  makeReviewEntry,
  makeStatistics,
  makeVariedProfile,
} from "./people-fixtures.js";

const people = $state<{ list: TenantOverviewItem[] }>({ list: [] });
const reads = vi.hoisted(() => ({ personReviews: [] as { tenantId: string; days: number }[] }));

function reviewOf(list: TenantOverviewItem[]): TenantReviewResponse {
  return makeReview(
    list.map((person, index) =>
      makeReviewEntry(person, {
        statistics: makeStatistics({
          hourlyProfile: index % 2 === 0 ? makeVariedProfile() : makeHourlyProfile(),
          lowWear: index === 3,
        }),
      })
    )
  );
}

vi.mock("$app/navigation", () => ({ goto: async () => {}, replaceState: () => {}, afterNavigate: () => {} }));

vi.mock("#lib/websocket/websocket-client.svelte.js", () => import("./people-socket-fixture.svelte.js"));

vi.mock("#lib/api/generated/myTenants.generated.remote.js", () => ({
  getGroups: () => ({ current: [], error: undefined, loading: false, refresh: async () => {} }),
  getOverview: () => ({
    get current() {
      return { tenants: people.list };
    },
    error: undefined,
    loading: false,
    refresh: async () => {},
  }),
  getReview: () => ({
    get current() {
      return reviewOf(people.list);
    },
    error: undefined,
    loading: false,
    refresh: async () => {},
  }),
  getPerson: ({ tenantId }: { tenantId: string }) => ({
    get current() {
      const person = people.list.find((p) => p.tenantId === tenantId);
      return person ? makeDetail(person) : undefined;
    },
    error: undefined,
    loading: false,
    refresh: async () => {},
  }),
  getPersonReview: (args: { tenantId: string; days: number }) => {
    reads.personReviews.push(args);
    return {
      get current() {
        return reviewOf(people.list.filter((p) => p.tenantId === args.tenantId));
      },
      error: undefined,
      refresh: async () => {},
    };
  },
}));

import PeoplePage from "./PeoplePage.svelte";

function openAt(search: string) {
  pageState.url = new URL(`http://localhost/${search}`);
  return render(PeoplePage);
}

function scheme(dark: boolean) {
  document.documentElement.classList.toggle("dark", dark);
  document.documentElement.style.colorScheme = dark ? "dark" : "";
  document.body.classList.toggle("bg-background", dark);
}

beforeEach(() => {
  pageState.data = { baseDomain: "example.com" };
  people.list = Array.from({ length: 6 }, (_, i) => makePerson({ slug: `person${i}` }));
  reads.personReviews = [];
});

afterEach(() => scheme(false));

describe("glucose by hour on the People page", () => {
  it.each([
    { width: 1440, height: 900, dark: false },
    { width: 1440, height: 900, dark: true },
    { width: 390, height: 844, dark: false },
    { width: 390, height: 844, dark: true },
  ])("shows the panel's profile for the lens period at $width px (dark: $dark)", async ({ width, height, dark }) => {
    await page.viewport(width, height);
    scheme(dark);
    openAt("?lens=review&days=30&person=person0");

    const panel = page.getByTestId("person-panel");
    await expect.element(panel.getByTestId("profile-chart")).toBeVisible();
    await expect.element(panel.getByTestId("person-profile-period")).toHaveTextContent("Last 30 days");
    expect(reads.personReviews).toHaveLength(0);
    await page.screenshot({ path: `test-results/people-review-${width}-${dark ? "dark" : "light"}.png` });
  });

  it("draws each row's profile in the colours of the glucose ranges at the widest layout", async () => {
    await page.viewport(1440, 900);
    openAt("?lens=review&days=14");

    const first = page.getByTestId("review-profile").first();
    await expect.element(first).toBeVisible();
    await expect.poll(() => first.element().querySelectorAll("[data-zone]").length).toBe(5);
    expect(first.element().getBoundingClientRect().height).toBe(32);
    await page.screenshot({ path: "test-results/people-review-rows-1440-light.png" });
  });

  it("reads the open person's last 14 days in the Now lens", async () => {
    await page.viewport(1440, 900);
    openAt("?person=person1");

    const panel = page.getByTestId("person-panel");
    await expect.element(panel.getByTestId("profile-chart")).toBeVisible();
    await expect.element(panel.getByTestId("person-profile-period")).toHaveTextContent("Last 14 days");
    expect(reads.personReviews.at(-1)).toEqual({ tenantId: people.list[1].tenantId, days: 14 });
    await page.screenshot({ path: "test-results/people-now-1440-light.png" });
  });
});
