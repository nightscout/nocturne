import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import { glucoseChartLookback } from "#lib/stores/appearance-store.svelte.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const {
  now,
  store,
  pills: shown,
  settings,
  summary,
} = vi.hoisted(() => {
  const now = Date.UTC(2026, 5, 14, 9, 30, 0);
  return {
    now,
    store: {
      currentBG: 160,
      currentReadingLoaded: true,
      currentEntry: { mills: now - 2 * 60 * 1000, sgv: 160 },
      now,
      isConnected: true,
      connectionUnavailable: false,
      entries: [{ mills: now, sgv: 160 }],
      direction: "FortyFiveDown",
      demoMode: false,
      currentReservoir: 45.5 as number | null,
      currentLinkBatteryVoltage: null,
      reservoirMills: Date.now() as number | null,
      trackerInstances: [] as unknown[],
      trackerDefinitions: [] as unknown[],
      legacyFallbacks: [] as unknown[],
      isReady: true,
      noteTreatmentWrite: () => {},
      readFailed: () => false,
      readRefused: () => false,
      awaitsFirstRead: () => false,
      refreshTrackers: () => {},
    },
    pills: {
      iob: { display: "3.27U" },
      cob: { display: "11g" },
      basal: { display: "1.200U", scheduledBasal: 1.2 },
      loop: {
        level: "none",
        status: "looping",
        lastLoopTime: now - 2 * 60 * 1000,
        loopName: "Loop",
        eventualBG: 101,
      },
      iobMissingSettings: [],
      cobMissingSettings: [],
    },
    settings: { features: { trackerPills: { enabled: false } } },
    summary: {
      current: undefined as
        | { mills: number; sgv: number; status: string; delta?: number }
        | undefined,
    },
  };
});

vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  getRealtimeStore: () => store,
  tryGetRealtimeStore: () => store,
}));

vi.mock("#lib/stores/status-pills.svelte.js", () => ({
  statusPills: () => shown,
}));

vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () => remoteQuery(() => settings),
}));

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => ({ current: summary.current })),
}));

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

import CurrentBGDisplay from "./current-bg-display-test-wrapper.svelte";

const header = () => page.getByTestId("nightscout-status");
const pills = () =>
  Array.from(
    document.querySelectorAll<HTMLElement>("[data-testid=nightscout-status] [data-pill]")
  ).map((pill) => ({
    label: pill.querySelector("[data-pill-label]")?.textContent?.trim(),
    value: pill.querySelector("[data-pill-value]")?.textContent?.trim(),
  }));

/** Shows the reading as taken `minutes` ago, with what the server says of it. */
function readAt(minutes: number, status = GlucoseStatus.InRange, delta?: number) {
  store.currentEntry = { mills: now - minutes * 60 * 1000, sgv: 160 };
  summary.current = { ...store.currentEntry, status, delta };
}

describe("CurrentBGDisplay layout=nightscout", () => {
  beforeEach(() => {
    glucoseChartLookback.current = 4;
    readAt(2, GlucoseStatus.InRange, -4);
  });

  afterEach(() => {
    store.currentReservoir = 45.5;
    store.reservoirMills = Date.now();
  });

  it("lays out the clock, reading, trend arrow and Hours row", async () => {
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await expect.element(header()).toBeInTheDocument();
    const root = document.querySelector("[data-testid=nightscout-status]")!;
    expect(root.querySelector(".ns-current-bg")?.textContent).toContain("160");
    expect(root.querySelector(".ns-direction")?.textContent).toContain("↘");
    expect(root.querySelector(".ns-clock")?.textContent?.trim()).not.toBe("");
    expect(
      page
        .getByRole("radio")
        .elements()
        .map((e) => e.textContent?.trim())
    ).toEqual(["2", "3", "4", "6", "12", "24", "48"]);
  });

  it("colours the reading by its status and names no range", async () => {
    readAt(2, GlucoseStatus.High);
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await expect.element(header()).toBeInTheDocument();
    await vi.waitFor(() =>
      expect(document.querySelector(".ns-bg-button")?.classList).toContain("text-glucose-high-text")
    );
    expect(page.getByText("High", { exact: true }).elements()).toHaveLength(0);
  });

  it("gives a stale reading no range color", async () => {
    readAt(13, GlucoseStatus.High);
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await expect.element(page.getByText("13 min ago")).toBeInTheDocument();
    expect(document.querySelector(".ns-bg-button")?.className).not.toMatch(/text-glucose-/);
  });

  it("shows the Nightscout pills, the delta value first and the age as one text", async () => {
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await expect.element(header()).toBeInTheDocument();
    await vi.waitFor(() => {
      expect(pills()).toEqual(
        expect.arrayContaining([
          { label: "mg/dL", value: "-4" },
          { label: "IOB", value: "3.27U" },
          { label: "COB", value: "11g" },
          { label: "Basal", value: "1.200U" },
          { label: undefined, value: "2 min ago" },
          { label: "Pump", value: "45.5U" },
        ])
      );
    });
    const flipped = document.querySelectorAll("[data-pill-flip] [data-pill]");
    expect(flipped).toHaveLength(1);
  });

  it("leaves out the delta pill when the server has no change", async () => {
    readAt(2);
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await expect.element(header()).toBeInTheDocument();
    await vi.waitFor(() => expect(pills().map((p) => p.label)).toContain("IOB"));
    expect(pills().map((p) => p.label)).not.toContain("mg/dL");
  });

  it("words the loop pill as Nightscout does", async () => {
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await vi.waitFor(() => {
      const loop = pills().find((p) => p.label?.startsWith("Loop"));
      expect(loop?.label).toBe("Loop ↻");
      expect(loop?.value).toContain("↝");
    });
  });

  it("dates the pump pill when the pump went silent", async () => {
    store.reservoirMills = Date.now() - 3 * 60 * 60 * 1000;
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await vi.waitFor(() =>
      expect(pills().find((p) => p.label === "Pump")?.value).toContain("45.5U · 3h ago")
    );
  });

  it("leaves out the pump pill when the pump reports no reservoir", async () => {
    store.currentReservoir = null;
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await expect.element(header()).toBeInTheDocument();
    expect(pills().map((p) => p.label)).not.toContain("Pump");
  });

  it("shows no arrow and no change for a stale reading", async () => {
    readAt(2, GlucoseStatus.InRange, 5);
    const current = await render(CurrentBGDisplay, { layout: "nightscout" });
    const arrow = () => document.querySelector(".ns-direction")?.textContent;
    await vi.waitFor(() => expect(pills().map((p) => p.label)).toContain("mg/dL"));
    expect(arrow()).not.toBe("");
    current.unmount();

    readAt(60, GlucoseStatus.InRange, 5);
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await vi.waitFor(() => expect(pills().map((p) => p.label)).toContain("IOB"));
    expect(arrow()).toBe("");
    expect(pills().map((p) => p.label)).not.toContain("mg/dL");
  });

  it("shows no arrow for a newest reading without a value", async () => {
    const { currentBG, currentEntry } = store;
    store.currentBG = 0;
    store.currentEntry = { mills: now, sgv: 0 };
    try {
      await render(CurrentBGDisplay, { layout: "nightscout" });

      await expect.element(page.getByText("—", { exact: true })).toBeVisible();
      expect(document.querySelector(".ns-direction")?.textContent).toBe("");
    } finally {
      Object.assign(store, { currentBG, currentEntry });
    }
  });

  it("strikes through a stale reading and marks its age urgent", async () => {
    readAt(60);
    await render(CurrentBGDisplay, { layout: "nightscout" });

    await expect.element(header()).toBeInTheDocument();
    expect(document.querySelector(".ns-bg-button")?.classList).toContain("ns-stale");
    const age = Array.from(document.querySelectorAll("[data-pill-value]")).find((v) =>
      v.textContent?.includes("60 min ago")
    );
    // The urgent level also carries an icon and its screen-reader word.
    expect(age?.textContent).toContain("Urgent:");
    expect(age?.classList).toContain("text-severity-urgent");
  });

  it("sets the chart window from the Hours row and keeps it when clicked again", async () => {
    await render(CurrentBGDisplay, { layout: "nightscout" });

    const twelve = page.getByRole("radio", { name: "12", exact: true });
    await twelve.click();
    expect(glucoseChartLookback.current).toBe(12);
    await expect.element(twelve).toHaveAttribute("data-state", "on");

    await twelve.click();
    expect(glucoseChartLookback.current).toBe(12);
    await expect.element(twelve).toHaveAttribute("data-state", "on");
  });
});
