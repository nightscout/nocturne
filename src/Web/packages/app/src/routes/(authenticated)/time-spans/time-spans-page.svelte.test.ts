import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

type Range = { from: number; to: number };
const asked = vi.hoisted(() => ({ overview: [] as Range[], stage: [] as Range[] }));

vi.mock("./data.remote", () => ({
  getTimelineOverview: (range: Range) => {
    asked.overview.push(range);
    return remoteQuery(() => ({
      history: {
        versions: [{ startMills: range.from, endMills: range.to, profileName: "Day" }],
        changes: [{ mills: range.from + 6 * 3_600_000, profileName: "Day", attributes: [] }],
      },
      glucose: null,
    }));
  },
  getTimelineStage: (range: Range) => {
    asked.stage.push(range);
    return remoteQuery(() => ({
      lanes: null,
      glucose: null,
      basalDelivery: null,
      pumpModes: null,
      overrides: null,
      activities: null,
      sleep: null,
      deviceEvents: null,
    }));
  },
  getChangeGlucose: () => remoteQuery(() => null),
}));

vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getV4ApiLimits: () => remoteQuery(() => undefined),
}));

const setupsAsked = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/generated/aidConfigurations.generated.remote.js", () => ({
  getAidConfigurations: setupsAsked,
}));

vi.mock("$app/state", async (original) => {
  const { reactiveFields } = await import("#lib/test-stubs/reactive-fields.svelte.js");
  const stub = await original<typeof import("$app/state")>();
  return { ...stub, page: reactiveFields({ ...stub.page }) };
});

import TimeSpansPage from "./+page.svelte";

const open = async (search: string, reportTimeZone: string) => {
  pageState.url = new URL(`http://localhost/time-spans${search}`);
  pageState.data = { reportTimeZone };
  return render(TimeSpansPage, {});
};

describe("time spans page", () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 2, 15, 10, 30) });
    asked.overview = [];
    asked.stage = [];
  });
  afterEach(() => {
    vi.useRealTimers();
    pageState.url = new URL("http://localhost");
    pageState.data = {};
  });

  it("reads the last days of a patient whose date is ahead of the viewer's", async () => {
    // Kiritimati, 14 hours ahead of UTC, is at 00:30 on the 16th.
    await open("?days=2", "Pacific/Kiritimati");

    expect(asked.overview.at(-1)).toEqual({
      from: Date.parse("2026-03-14T10:00:00Z"),
      to: Date.parse("2026-03-15T10:30:00Z"),
    });
    await expect
      .element(page.getByText("Dates and times are in the Pacific/Kiritimati time zone."))
      .toBeVisible();
  });

  it("reads the days ahead of the ones a preset left in the address", async () => {
    await open("?days=1&from=2026-03-15&to=2026-03-15", "Pacific/Kiritimati");

    expect(asked.overview.at(-1)?.from).toBe(Date.parse("2026-03-15T10:00:00Z"));
  });

  it("shows the AAPS setups of its range", async () => {
    setupsAsked.mockImplementation(() =>
      remoteQuery(() => ({
        from: 0,
        to: 1,
        recorded: true,
        configurations: [],
        unknown: [{ from: 0, to: 1 }],
      }))
    );
    pageState.url = new URL("http://localhost/time-spans?days=1");
    pageState.data = { reportTimeZone: "UTC", effectivePermissions: ["therapy.read"] };
    await render(TimeSpansPage, {});

    await expect.element(page.getByText("Setup not known")).toBeVisible();
    expect(setupsAsked).toHaveBeenLastCalledWith({
      from: "2026-03-15T00:00:00.000Z",
      to: "2026-03-15T10:30:00.000Z",
    });
  });

  it("keeps its range past the patient's midnight until another range is selected", async () => {
    vi.setSystemTime(Date.UTC(2026, 2, 15, 23, 50));
    const preset = "?days=1&from=2026-03-15&to=2026-03-15";
    await open(preset, "UTC");
    const loaded = {
      from: Date.parse("2026-03-15T00:00:00Z"),
      to: Date.parse("2026-03-15T23:50:00Z"),
    };
    expect(asked.overview.at(-1)).toEqual(loaded);

    vi.setSystemTime(Date.UTC(2026, 2, 16, 0, 10));
    pageState.url = new URL(`http://localhost/time-spans${preset}&hide=pump`);
    pageState.data = { reportTimeZone: "UTC" };
    await expect
      .element(page.getByRole("button", { name: "Show Pump and loop" }))
      .toHaveAttribute("aria-pressed", "false");
    expect(asked.overview.at(-1)).toEqual(loaded);

    pageState.url = new URL("http://localhost/time-spans?days=1&from=2026-03-16&to=2026-03-16");
    await vi.waitFor(() =>
      expect(asked.overview.at(-1)).toEqual({
        from: Date.parse("2026-03-16T00:00:00Z"),
        to: Date.parse("2026-03-16T00:10:00Z"),
      })
    );
  });

  it("cuts named days at the patient's midnights, and draws and words them on that clock", async () => {
    const screen = await open("?from=2026-03-10&to=2026-03-10", "Pacific/Niue");

    // Niue is 11 hours behind UTC.
    expect(asked.overview.at(-1)).toEqual({
      from: Date.parse("2026-03-10T11:00:00Z"),
      to: Date.parse("2026-03-11T11:00:00Z") - 1,
    });
    await expect.element(page.getByText(/Mar 10, 2026, 12:00\sAM –/)).toBeVisible();
    await expect.element(page.getByText(/Mar 10, 2026, 11:59\sPM/)).toBeVisible();

    const stage = screen.getByRole("group", { name: "Therapy timeline lanes" });
    const ticks = [...stage.element().querySelectorAll<HTMLElement>('[style*="--tick-left"]')].map(
      (tick) => [
        tick.textContent.trim(),
        Math.round(parseFloat(tick.style.getPropertyValue("--tick-left")) * 10) / 10,
      ]
    );
    expect(ticks[0]).toEqual(["Mar 10", 0]);
    expect(ticks.map(([label]) => label)).toContain("6 AM");
    expect(ticks.find(([label]) => label === "6 AM")?.[1]).toBe(25);

    for (const mark of screen.getByRole("button", { name: /^Profile edit/ }).elements())
      expect(mark.getAttribute("aria-label")).toMatch(/Mar 10, 0?6:00\sAM/);
  });
});
