import type { Component } from "svelte";
import {
  deferredQuery,
  remoteQuery,
  remoteQueryError,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { beforeEach, describe, expect, it, vi } from "vitest";

type Excluded = { minutes?: number; periods?: number };
const served = vi.hoisted(() => ({
  current: undefined as Excluded | undefined,
  /** The answer for a period by its start, in place of `current`. */
  byStart: {} as Record<string, Excluded>,
  /** The query itself, in place of a settled one. */
  query: null as RemoteQueryStub<unknown> | null,
  asked: [] as { startDate: string; endDate: string }[],
}));

vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getExcludedTime: (range: { startDate: string; endDate: string }) => {
    served.asked.push(range);
    return served.query ?? remoteQuery(() => served.byStart[range.startDate] ?? served.current);
  },
}));

import ExcludedTimeNotice from "./ExcludedTimeNotice.svelte";
import Harness, { printContexts } from "./ReportPrintHarness.test.svelte";

const from = new Date("2026-11-01T00:00:00Z");
const to = new Date("2026-11-15T00:00:00Z");
const later = new Date("2026-11-15T12:00:00Z");

describe("ExcludedTimeNotice", () => {
  beforeEach(() => {
    served.current = undefined;
    served.byStart = {};
    served.query = null;
    served.asked = [];
    pageState.data = {
      effectivePermissions: ["glucose.read", "reports.read"],
      user: { id: "member" },
    };
  });

  it("says how much of the period statistics do not use, and in how many parts", async () => {
    served.current = { minutes: 150, periods: 2 };
    await render(ExcludedTimeNotice, { periods: [{ from, to }] });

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
    await render(ExcludedTimeNotice, { periods: [{ from, to }] });

    await expect
      .element(page.getByText("Statistics do not use < 1m of this report period"))
      .toBeVisible();
  });

  it("shows nothing when the period has no excluded time", async () => {
    served.current = { minutes: 0, periods: 0 };
    const { container } = await render(ExcludedTimeNotice, { periods: [{ from, to }] });

    expect(container.querySelector("[data-testid='excluded-time']")).toBeNull();
  });

  it("does not ask for the excluded time without glucose read", async () => {
    pageState.data = { effectivePermissions: ["reports.read"] };
    served.current = { minutes: 150, periods: 2 };
    const { container } = await render(ExcludedTimeNotice, { periods: [{ from, to }] });

    expect(served.asked).toEqual([]);
    expect(container.querySelector("[data-testid='excluded-time']")).toBeNull();
  });

  it("links to data quality when the viewer may open that report", async () => {
    served.current = { minutes: 150, periods: 2 };
    await render(ExcludedTimeNotice, { periods: [{ from, to }] });

    await expect.element(page.getByRole("link", { name: "See data quality" })).toBeVisible();
  });

  it("links a public link that holds glucose and reports to data quality", async () => {
    pageState.data = { effectivePermissions: ["glucose.read", "reports.read"], isShareHost: true };
    served.current = { minutes: 150, periods: 2 };
    await render(ExcludedTimeNotice, { periods: [{ from, to }] });

    await expect.element(page.getByRole("link", { name: "See data quality" })).toBeVisible();
  });

  it("keeps the note but drops the link on a public link with glucose only", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"], isShareHost: true };
    served.current = { minutes: 150, periods: 2 };
    await render(ExcludedTimeNotice, { periods: [{ from, to }] });

    await expect
      .element(page.getByText("Statistics do not use 2h 30m of this report period"))
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "See data quality" }))
      .not.toBeInTheDocument();
  });

  it("names each of several periods that leave time out, and only those", async () => {
    served.current = { minutes: 150, periods: 1 };
    served.byStart = { [later.toISOString()]: { minutes: 0, periods: 0 } };
    await render(ExcludedTimeNotice, {
      periods: [
        { from, to, label: "Prior 14 days" },
        { from: later, to: new Date("2026-11-29T00:00:00Z"), label: "Last 14 days" },
      ],
    });

    await expect
      .element(page.getByText("Statistics do not use some of the time in this report"))
      .toBeVisible();
    await expect.element(page.getByRole("listitem")).toMatchTextContent("Prior 14 days: 2h 30m");
    await expect
      .element(page.getByText(/One part of the period has readings that a person/))
      .toBeVisible();
    expect(served.asked).toHaveLength(2);
  });

  describe("on paper", () => {
    const Report = (...[anchor]: Parameters<typeof ExcludedTimeNotice>) =>
      ExcludedTimeNotice(anchor, { periods: [{ from, to }] });

    it("holds the print until the note is on the page", async () => {
      const answer = deferredQuery<{ minutes: number; periods: number }>();
      let arrived!: () => void;
      const refreshed = new Promise<void>((resolve) => (arrived = resolve));
      served.query = Object.assign(answer.query, { refresh: () => refreshed });
      await render(Harness, { report: Report as unknown as Component });

      let prepared = false;
      const preparing = printContexts
        .at(-1)!
        .prepare()
        .then(() => (prepared = true));
      await new Promise((done) => setTimeout(done, 20));
      expect(prepared).toBe(false);

      answer.settle({ minutes: 150, periods: 2 });
      await answer.query;
      arrived();
      await preparing;
      await expect.element(page.getByTestId("excluded-time")).toBeVisible();
    });

    it("does not print without the note when the time cannot be read", async () => {
      served.query = remoteQueryError({ status: 500 });
      await render(Harness, { report: Report as unknown as Component });

      await expect(printContexts.at(-1)!.prepare()).rejects.toBeTruthy();
    });

    it("prints for a reader without glucose read, who has no note to wait for", async () => {
      pageState.data = { effectivePermissions: ["reports.read"] };
      served.query = remoteQueryError({ status: 403 });
      await render(Harness, { report: Report as unknown as Component });

      await expect(printContexts.at(-1)!.prepare()).resolves.toBeUndefined();
    });
  });
});
