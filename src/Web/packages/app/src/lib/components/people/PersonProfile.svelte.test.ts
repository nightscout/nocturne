import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { TenantReviewUnavailable, type TenantReviewResponse } from "@nocturne/api-client";
import {
  makePerson,
  makeReview,
  makeReviewEntry,
  makeStatistics,
  makeVariedProfile,
} from "./people-fixtures.js";
import type { ReviewState } from "./review-lens.js";
import { handlers } from "./people-overview-mock.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const own = $state<{ data: TenantReviewResponse | undefined; error: unknown }>({
  data: undefined,
  error: undefined,
});

const reads = vi.hoisted(() => ({
  asked: [] as { tenantId: string; days: number }[],
  refreshed: 0,
}));

vi.mock(
  "#lib/api/generated/myTenants.generated.remote.js",
  () => import("./people-overview-mock.js")
);

handlers.personReview = (args) => {
  reads.asked.push(args);
  return remoteQuery(() => own.data, {
    error: () => own.error,
    refresh: () => void reads.refreshed++,
  });
};

import PersonProfile from "./PersonProfile.svelte";

const amy = makePerson({ slug: "amy" });
const bob = makePerson({ slug: "bob" });

function reviewOf(statistics: Parameters<typeof makeStatistics>[0] = {}) {
  return makeReview([
    makeReviewEntry(amy, {
      statistics: makeStatistics({ hourlyProfile: makeVariedProfile(), ...statistics }),
    }),
  ]);
}

function ready(response: TenantReviewResponse, days: 14 | 30 | 90): ReviewState {
  return { status: "ready", response, days, refreshing: false };
}

function section() {
  return page.getByTestId("person-profile");
}

beforeEach(async () => {
  await page.viewport(420, 500);
  own.data = undefined;
  own.error = undefined;
  reads.asked = [];
  reads.refreshed = 0;
});

describe("the panel's glucose by hour in the Now lens", () => {
  it("reads the person's last 14 days and draws the full profile under its period", async () => {
    own.data = reviewOf();
    await render(PersonProfile, { person: amy });

    await expect.element(section().getByTestId("profile-chart")).toBeVisible();
    expect(reads.asked).toEqual([{ tenantId: amy.tenantId, days: 14 }]);
    await expect.element(section().getByRole("heading", { name: "Glucose by hour" })).toBeVisible();
    await expect
      .element(section().getByTestId("person-profile-period"))
      .toMatchTextContent("Last 14 days · mg/dL");
    expect(section().getByTestId("review-limited").elements()).toHaveLength(0);
    await page.screenshot({ path: "test-results/agp-panel-section-light.png" });
  });

  it("shows a loading state while the read is pending", async () => {
    await render(PersonProfile, { person: amy });

    await expect.element(section().getByTestId("review-loading")).toBeInTheDocument();
    expect(section().getByTestId("profile-chart").elements()).toHaveLength(0);
  });

  it("says the statistics did not load, and reads again on Try again", async () => {
    own.error = new Error("failed");
    await render(PersonProfile, { person: amy });

    await expect
      .element(section().getByTestId("person-profile-failed"))
      .toMatchTextContent("The statistics did not load.");
    await section().getByRole("button", { name: "Try again" }).click();
    expect(reads.refreshed).toBe(1);
  });

  it("never shows another person's response", async () => {
    own.data = reviewOf();
    await render(PersonProfile, { person: bob });

    await expect
      .element(section().getByTestId("review-notice"))
      .toMatchTextContent("The statistics did not load.");
    expect(section().getByTestId("profile-chart").elements()).toHaveLength(0);
  });

  it("says limited data and hatches the profile when the sensor was worn too little", async () => {
    own.data = reviewOf({ lowWear: true, cgmActivePercent: 40 });
    await render(PersonProfile, { person: amy });

    await expect
      .element(section().getByTestId("review-limited"))
      .toMatchTextContent("Limited data");
    expect(section().getByTestId("profile-chart").element().hasAttribute("data-limited")).toBe(
      true
    );
  });

  it("says there are not enough readings when no hour has a figure", async () => {
    const none = Array.from({ length: 24 }, () => undefined);
    own.data = reviewOf({
      hourlyProfile: { p5: none, p25: none, p50: none, p75: none, p95: none },
    });
    await render(PersonProfile, { person: amy });

    await expect
      .element(section().getByTestId("person-profile-none"))
      .toMatchTextContent("Not enough readings in this period.");
  });

  it("says there are no readings when the period has no figure at all", async () => {
    own.data = makeReview([makeReviewEntry(amy, { statistics: {} })]);
    await render(PersonProfile, { person: amy });

    await expect
      .element(section().getByTestId("review-notice"))
      .toMatchTextContent("No readings in this period.");
  });

  it("says why when the caller is limited to 24 hours", async () => {
    own.data = makeReview([
      makeReviewEntry(amy, {
        statistics: undefined,
        unavailable: TenantReviewUnavailable.HistoryLimited,
      }),
    ]);
    await render(PersonProfile, { person: amy });

    await expect
      .element(section().getByTestId("review-notice"))
      .toMatchTextContent("24 hours only.");
  });
});

describe("the panel's glucose by hour in the Review lens", () => {
  it("draws the review's own figures under the lens period, and reads nothing more", async () => {
    await render(PersonProfile, { person: amy, review: ready(reviewOf(), 30), days: 30 });

    await expect.element(section().getByTestId("profile-chart")).toBeVisible();
    await expect
      .element(section().getByTestId("person-profile-period"))
      .toMatchTextContent("Last 30 days");
    expect(reads.asked).toHaveLength(0);
  });

  it("shows a loading state while the review is read", async () => {
    await render(PersonProfile, { person: amy, review: { status: "loading" }, days: 90 });

    await expect.element(section().getByTestId("review-loading")).toBeInTheDocument();
    await expect
      .element(section().getByTestId("person-profile-period"))
      .toMatchTextContent("Last 90 days");
  });

  it("says the statistics did not load when the review failed, with no button of its own", async () => {
    await render(PersonProfile, { person: amy, review: { status: "failed" }, days: 14 });

    await expect.element(section().getByTestId("person-profile-failed")).toBeVisible();
    expect(section().getByRole("button").elements()).toHaveLength(0);
  });
});
