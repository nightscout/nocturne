import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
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
    return remoteQuery(() => served.current);
  },
}));

import ExcludedTimeNotice from "./ExcludedTimeNotice.svelte";

const from = new Date("2026-11-01T00:00:00Z");
const to = new Date("2026-11-15T00:00:00Z");

describe("ExcludedTimeNotice", () => {
  beforeEach(() => {
    served.current = undefined;
    served.asked = [];
    pageState.data = {
      effectivePermissions: ["glucose.read", "reports.read"],
      user: { id: "member" },
    };
  });

  it("says how much of the period statistics do not use, and in how many parts", async () => {
    served.current = { minutes: 150, periods: 2 };
    await render(ExcludedTimeNotice, { from, to });

    await expect
      .element(page.getByText("Statistics do not use 2h 30m of this report period"))
      .toBeVisible();
    await expect
      .element(
        page.getByText(
          /2 parts of the period have readings that a person or the sensor marked as not accurate\./
        )
      )
      .toBeVisible();
    expect(served.asked).toEqual([{ startDate: from.toISOString(), endDate: to.toISOString() }]);
  });

  it("words excluded time under a minute as less than a minute, not none", async () => {
    served.current = { minutes: 0.4, periods: 1 };
    await render(ExcludedTimeNotice, { from, to });

    await expect
      .element(page.getByText("Statistics do not use < 1m of this report period"))
      .toBeVisible();
  });

  it("shows nothing when the period has no excluded time", async () => {
    served.current = { minutes: 0, periods: 0 };
    const { container } = await render(ExcludedTimeNotice, { from, to });

    expect(container.querySelector("[data-testid='excluded-time']")).toBeNull();
  });

  it("does not ask for the excluded time without glucose read", async () => {
    pageState.data = { effectivePermissions: ["reports.read"] };
    served.current = { minutes: 150, periods: 2 };
    const { container } = await render(ExcludedTimeNotice, { from, to });

    expect(served.asked).toEqual([]);
    expect(container.querySelector("[data-testid='excluded-time']")).toBeNull();
  });

  it("links to data quality when the viewer may open that report", async () => {
    served.current = { minutes: 150, periods: 2 };
    await render(ExcludedTimeNotice, { from, to });

    await expect.element(page.getByRole("link", { name: "See data quality" })).toBeVisible();
  });

  it("links a public link that holds glucose and reports to data quality", async () => {
    pageState.data = { effectivePermissions: ["glucose.read", "reports.read"], isShareHost: true };
    served.current = { minutes: 150, periods: 2 };
    await render(ExcludedTimeNotice, { from, to });

    await expect.element(page.getByRole("link", { name: "See data quality" })).toBeVisible();
  });

  it("keeps the note but drops the link on a public link with glucose only", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"], isShareHost: true };
    served.current = { minutes: 150, periods: 2 };
    await render(ExcludedTimeNotice, { from, to });

    await expect
      .element(page.getByText("Statistics do not use 2h 30m of this report period"))
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "See data quality" }))
      .not.toBeInTheDocument();
  });
});
