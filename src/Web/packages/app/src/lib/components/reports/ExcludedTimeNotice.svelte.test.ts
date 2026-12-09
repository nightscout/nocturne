import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { beforeEach, describe, expect, it, vi } from "vitest";

const served = vi.hoisted(() => ({
  current: undefined as { minutes?: number; periods?: number } | undefined,
  asked: [] as { startDate: string; endDate: string }[],
}));

vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getExcludedTime: (range: { startDate: string; endDate: string }) => {
    served.asked.push(range);
    return { current: served.current };
  },
}));

vi.mock("#lib/utils/formatting.js", async (original) => ({
  ...(await original<typeof import("#lib/utils/formatting.js")>()),
  formatLocale: () => "en-US",
}));

import ExcludedTimeNotice from "./ExcludedTimeNotice.svelte";

const from = new Date("2026-11-01T00:00:00Z");
const to = new Date("2026-11-15T00:00:00Z");

describe("ExcludedTimeNotice", () => {
  beforeEach(() => {
    served.current = undefined;
    served.asked = [];
    pageState.data = { effectivePermissions: ["glucose.read"] };
  });

  it("says how much of the period statistics do not use, and in how many parts", async () => {
    served.current = { minutes: 150, periods: 2 };
    render(ExcludedTimeNotice, { from, to });

    await expect
      .element(
        page.getByText("Statistics do not use 2.5 hr of this report period")
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText(
          /2 parts of the period are marked as not accurate, or the sensor flagged their readings\./
        )
      )
      .toBeVisible();
    expect(served.asked).toEqual([
      { startDate: from.toISOString(), endDate: to.toISOString() },
    ]);
  });

  it("shows nothing when the period has no excluded time", () => {
    served.current = { minutes: 0, periods: 0 };
    const { container } = render(ExcludedTimeNotice, { from, to });

    expect(container.querySelector("[data-testid='excluded-time']")).toBeNull();
  });

  it("does not ask for the excluded time without glucose read", () => {
    pageState.data = { effectivePermissions: ["reports.read"] };
    served.current = { minutes: 150, periods: 2 };
    const { container } = render(ExcludedTimeNotice, { from, to });

    expect(served.asked).toEqual([]);
    expect(container.querySelector("[data-testid='excluded-time']")).toBeNull();
  });
});
