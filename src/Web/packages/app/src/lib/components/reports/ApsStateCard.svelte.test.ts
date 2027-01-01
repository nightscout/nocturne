import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { afterEach, describe, expect, it } from "vitest";
import { SensorRangeSide, type ApsSnapshot } from "#lib/api/index.js";
import ApsStateCard from "./ApsStateCard.svelte";

const snapshot = {
  mills: Date.UTC(2026, 10, 18, 17, 10),
  iob: 0.42,
  cob: 12,
  enacted: true,
  enactedRate: 0.58,
  enactedDuration: 30,
} as ApsSnapshot;

describe("ApsStateCard", () => {
  it("shows the algorithm's reason for the decision", async () => {
    const reason = "COB: 12, Dev: 5, BGI: -2; Eventual BG 95 < 100, temp 0.58 for 30m";
    await render(ApsStateCard, { props: { snapshot: { ...snapshot, reason } as ApsSnapshot } });

    await expect.element(page.getByText("Reason", { exact: true })).toBeVisible();
    await expect.element(page.getByText(reason)).toBeVisible();
  });

  it("reads the time of the decision in the zone it is given", async () => {
    await render(ApsStateCard, { props: { snapshot, timeZone: "Asia/Kathmandu" } });

    await expect.element(page.getByText(/decision at (22|10):55/)).toBeVisible();
  });

  it("says HIGH and the number the loop used, and marks its forecast as an estimate", async () => {
    await render(ApsStateCard, {
      props: {
        snapshot: {
          ...snapshot,
          currentBg: 401,
          currentBgOutsideSensorRange: SensorRangeSide.Above,
          eventualBg: 250,
          forecastIsEstimate: true,
        },
      },
    });

    await expect
      .element(page.getByText("HIGH, loop used 401 mg/dL", { exact: true }))
      .toBeVisible();
    await expect.element(page.getByText("≈250 mg/dL", { exact: true })).toBeVisible();
  });

  it("shows a measured glucose and its forecast as numbers alone", async () => {
    await render(ApsStateCard, {
      props: { snapshot: { ...snapshot, currentBg: 180, eventualBg: 120 } },
    });

    await expect.element(page.getByText("180 mg/dL", { exact: true })).toBeVisible();
    await expect.element(page.getByText("120 mg/dL", { exact: true })).toBeVisible();
  });

  it("has no reason row when the snapshot carries none", async () => {
    await render(ApsStateCard, { props: { snapshot } });

    await expect.element(page.getByText("0.42U")).toBeVisible();
    await expect.element(page.getByText("Reason", { exact: true })).not.toBeInTheDocument();
  });

  describe("through a share link", () => {
    const own = pageState.data;
    afterEach(() => {
      pageState.data = own;
    });

    it.each([
      [false, 1],
      [true, 0],
    ])("has a target unless the link lacks it (%s)", async (isShareHost, count) => {
      pageState.data = { ...own, isShareHost };
      await render(ApsStateCard, { props: { snapshot } });

      await expect.element(page.getByText("0.42U")).toBeVisible();
      expect(page.getByText("Target", { exact: true }).elements()).toHaveLength(count);
    });
  });
});
