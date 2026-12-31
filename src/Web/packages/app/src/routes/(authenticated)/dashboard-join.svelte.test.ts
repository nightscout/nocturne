import { render } from "vitest-browser-svelte";
import { type ComponentProps, flushSync } from "svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { pendingQuery, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { GlucoseStatus, WidgetId, WidgetPlacement } from "@nocturne/api-client";
import { transformChartData } from "@nocturne/charts/core";
import type { TopWidgetId } from "#lib/components/dashboard/top-widget-ids.js";

const mocked = vi.hoisted(() => ({
  summary: undefined as unknown,
  settings: undefined as unknown,
}));

vi.mock("#lib/api/chart-data.remote.js", async () => {
  const { emptyChartDataQuery } = await import("#lib/test-stubs/empty-chart-data.js");
  return { getChartData: vi.fn(() => emptyChartDataQuery()) };
});
vi.mock("#lib/api/predictions.remote.js", () => ({
  getPredictions: vi.fn(() => remoteQuery(() => null)),
  getPredictionStatus: vi.fn(() =>
    remoteQuery(() => ({ available: true, source: "OrefWasm", missingSetting: null }))
  ),
}));
vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { servedChartOptions } = await import("#lib/test-fixtures/served-chart-options.js");
  return { getChartOptions: () => remoteQuery(() => servedChartOptions) };
});
vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => mocked.summary),
}));
vi.mock("#lib/api/generated/batteries.generated.remote.js", () => ({
  getCurrentBatteryStatus: () => pendingQuery(),
}));
vi.mock("#lib/api/generated/statistics.generated.remote.js", () => ({
  getMultiPeriodStatistics: () => pendingQuery(),
}));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => pendingQuery(),
  dismissSetupStrip: vi.fn(),
}));
vi.mock("#lib/api/generated/connectorStatus.generated.remote.js", () => ({
  getStatus: () => remoteQuery(() => []),
}));
vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () => remoteQuery(() => mocked.settings),
}));
// Writes the keys of the tour marks on the element they are for.
vi.mock("@nocturne/coach", async (importOriginal) => ({
  ...(await importOriginal<typeof import("@nocturne/coach")>()),
  coachmark: (steps: { key: string } | { key: string }[]) => (node: HTMLElement) => {
    node.dataset.coach = [steps]
      .flat()
      .map(({ key }) => key)
      .join(" ");
  },
}));
vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

import {
  colorTheme,
  dashboardTopWidgets,
  glucoseChartLookback,
  predictionMinutes,
} from "#lib/stores/appearance-store.svelte.js";
import { PAIR_HOLD_MS } from "#lib/stores/current-glucose-status.svelte.js";
import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import DashboardJoinHarness from "./DashboardJoinHarness.test.svelte";

type HarnessProps = ComponentProps<typeof DashboardJoinHarness>;

const MINUTE = 60_000;
const LAST: TopWidgetId[] = [WidgetId.TirChart, WidgetId.Tdd, WidgetId.BgDelta];

const pageData: HarnessProps["data"] = {
  tenantless: false,
  opening: null,
  reportTimeZone: null,
  dataSourceLabels: [],
  regionEnergyUnits: null,
  isAuthenticated: true,
  hasAccount: true,
  isShareHost: false,
  isWrappedHost: false,
  canViewRealtimeData: true,
  showBackupSignInPrompt: false,
  showRecoveryEmailPrompt: false,
  recoveryEmailHasAddress: false,
  relayNotice: { show: false },
  relayAlertStatus: { show: false },
  tenantTargets: [],
  isDemo: false,
  isGuestSession: false,
  isPlatformAdmin: false,
  isPlatformAccessGrant: false,
  isHandedOffSession: false,
  tenantSlug: "sleepy",
  baseDomain: null,
  guestExpiresAt: null,
  nextResetAt: null,
  nextVisitorResetAt: null,
  demoKind: null,
  lastSignIn: null,
  identityOffer: null,
  dashboardSlugs: [],
  effectivePermissions: ["*"],
  limitTo24Hours: false,
  refusedAsDemoSubject: false,
  refusedStaffWritesAsDemoSubject: false,
  demoPersona: null,
  onboardingComplete: true,
  pillRows: { desktop: 1, mobile: 1 },
  sidebarOpen: true,
  displayPreferences: [],
  displayLanguage: "en",
  serverPreferences: null,
  tenantPreferences: null,
  user: {
    subjectId: "subject-1",
    name: "Test User",
    roles: [],
    permissions: [],
  },
  initialChartData: {
    ...transformChartData({
      maxBasalRate: 0,
      maxIob: 0,
      minIob: 0,
      maxCob: 0,
      glucoseData: [],
    }),
    readAt: 0,
  },
  plotSnapshot: null,
  wideWindow: true,
  initialUiSettings: null,
  initialPredictionsAvailable: null,
  firstReading: null,
  firstSummary: null,
  statistics: null,
  streamedChartData: null,
  pulse: null,
  servedAt: null,
  PeoplePage: null,
};

const summary = $state<{ current?: object }>({});
mocked.summary = summary;
const settings = $state({
  features: { display: { focusHours: 3 }, widgets: [] as object[] },
  algorithm: { prediction: { enabled: true } },
});
mocked.settings = settings;

const layer = () => document.querySelector<SVGSVGElement>("[data-testid=reading-line]");
const fieldCell = () => document.querySelector<HTMLElement>("[data-testid=current-glucose-field]");
const tile = () => document.querySelector<HTMLElement>("[data-testid=current-glucose-tile]");
const plot = () => page.getByTestId("glucose-plot").element();
const card = () => plot().closest<HTMLElement>("[data-slot=card]")!;

/** The centres on the screen of the readings that the chart draws, from left to right. */
function drawnReadings() {
  const centres = [...plot().querySelectorAll("svg circle.opacity-90")].map((circle) => {
    const { left, top, width, height } = circle.getBoundingClientRect();
    return { x: left + width / 2, y: top + height / 2 };
  });
  return centres.sort((a, b) => a.x - b.x);
}
const newestDrawn = () => drawnReadings().at(-1)!;

/** A point of the drawn stroke on the screen: its start, or the end at the reading. */
function strokeAt(end: "start" | "end") {
  const stroke = layer()!.querySelector<SVGPathElement>(".stroke")!;
  const { x, y } = stroke.getPointAtLength(end === "end" ? stroke.getTotalLength() : 0);
  const at = new DOMPoint(x, y).matrixTransform(stroke.getScreenCTM()!);
  return { x: at.x, y: at.y };
}

const shows = () => layer()?.dataset.shows === "true";

function onTheReading(reading = newestDrawn()) {
  expect(shows()).toBe(true);
  const end = strokeAt("end");
  expect(Math.abs(end.x - reading.x), `x ${end.x} against ${reading.x}`).toBeLessThan(1);
  expect(Math.abs(end.y - reading.y), `y ${end.y} against ${reading.y}`).toBeLessThan(1);
}

const painted = () =>
  new Promise<void>((resolve) =>
    requestAnimationFrame(() => {
      const { port1, port2 } = new MessageChannel();
      port1.onmessage = () => resolve();
      port2.postMessage(null);
    })
  );
async function settled() {
  for (let i = 0; i < 6; i++) await painted();
}

interface Options {
  sidebar?: number;
  widgets?: TopWidgetId[];
  status?: GlucoseStatus;
  /** Minutes since the newest reading; no readings when null. */
  age?: number | null;
  /** Seconds after the start of its minute that the page is opened. */
  second?: number;
  /** Hours of readings before it. */
  hours?: number;
  data?: Partial<HarnessProps["data"]>;
  prepare?: (store: RealtimeStore) => void;
}

let store!: RealtimeStore;

const pointColor = () =>
  layer()!.querySelector<SVGGElement>("g")!.style.getPropertyValue("--point-light");

/** A chart payload of readings five minutes apart, the newest at `last`. */
const chartOf = (last: number, count = 72) => ({
  ...transformChartData({
    maxBasalRate: 1,
    maxIob: 0,
    minIob: 0,
    maxCob: 0,
    glucoseData: Array.from({ length: count }, (_, i) => ({
      time: last - (count - 1 - i) * 5 * MINUTE,
      sgv: 100 + (i % 40),
    })),
  }),
  readAt: 0,
});

async function dashboard({
  sidebar,
  widgets = LAST,
  status = GlucoseStatus.InRange,
  age = 3,
  second,
  hours = 6,
  data,
  prepare,
}: Options = {}) {
  dashboardTopWidgets.hydrate(widgets);
  const now =
    second === undefined ? Date.now() : Math.floor(Date.now() / MINUTE) * MINUTE + second * 1000;
  const readings =
    age === null
      ? []
      : Array.from({ length: hours * 12 }, (_, i) => ({
          time: now - (age + (hours * 12 - 1 - i) * 5) * MINUTE,
          sgv: 100 + (i % 40),
        }));
  const newest = readings.at(-1);
  summary.current = newest && { mills: newest.time, sgv: newest.sgv, status, delta: 4 };
  const screen = await render(DashboardJoinHarness, {
    data: {
      ...pageData,
      initialChartData: {
        ...transformChartData({
          maxBasalRate: 1,
          maxIob: 0,
          minIob: 0,
          maxCob: 0,
          glucoseData: readings,
          basalSeries: [{ timestamp: now - 48 * 60 * MINUTE, rate: 1, scheduledRate: 1 }],
        }),
        readAt: 0,
      },
      ...data,
    } as HarnessProps["data"],
    sidebar,
    onstore: (made: RealtimeStore) => {
      // The store outlives a test.
      made.heldReading = null;
      made.now = now;
      made.currentReadingLoaded = true;
      made.entries = newest
        ? ([{ _id: "newest", type: "sgv", mills: newest.time, sgv: newest.sgv }] as never)
        : [];
      store = made;
      prepare?.(made);
    },
  });
  return screen;
}

async function joined(options?: Options) {
  const screen = await dashboard(options);
  await vi.waitFor(() => onTheReading());
  await settled();
  onTheReading();
  return screen;
}

beforeEach(async () => {
  settings.features.widgets = [];
  settings.features.display.focusHours = 3;
  settings.algorithm.prediction.enabled = true;
  predictionMinutes.current = 30;
  glucoseChartLookback.current = 3;
  await page.viewport(1440, 1000);
});
afterEach(() => {
  colorTheme.current = "nocturne";
  predictionMinutes.current = 30;
  glucoseChartLookback.current = 6;
});

describe("the line from the current glucose field to the newest reading", () => {
  const cases = [768, 1024, 1280, 1440, 1920].flatMap((width) =>
    [256, 48].flatMap((sidebar) =>
      ([0, 30, 240] as const).map((forecast) => ({ width, sidebar, forecast }))
    )
  );

  it.each(cases)(
    "ends on it: $width px, a sidebar of $sidebar px, a forecast of $forecast minutes",
    async ({ width, sidebar, forecast }) => {
      await page.viewport(width, 1000);
      settings.algorithm.prediction.enabled = forecast > 0;
      if (forecast > 0) predictionMinutes.current = forecast;
      await joined({ sidebar });

      const field = fieldCell()!.getBoundingClientRect();
      const seam = card().getBoundingClientRect().top;
      expect(field.bottom, "the field touches the chart card").toBeCloseTo(seam, 0);
      // The line starts at the field: on its lower edge, or at its corner on the seam.
      const start = strokeAt("start");
      const under = newestDrawn().x >= field.left;
      expect(start.x).toBeGreaterThanOrEqual(field.left - 1);
      expect(start.x).toBeLessThanOrEqual(field.right + 1);
      expect(start.y - seam).toBeLessThan(under ? 36 : 2);
    }
  );

  it("runs along the seam to a reading left of the field, and straight down to one under it", async () => {
    await joined();
    expect(newestDrawn().x).toBeGreaterThan(fieldCell()!.getBoundingClientRect().left);
    expect(strokeAt("start").x).toBeCloseTo(strokeAt("end").x, 1);

    predictionMinutes.current = 240;
    await vi.waitFor(() => {
      expect(newestDrawn().x).toBeLessThan(fieldCell()!.getBoundingClientRect().left);
      onTheReading();
    });
    expect(strokeAt("start").x).toBeCloseTo(fieldCell()!.getBoundingClientRect().left, 0);
  });

  it("follows each frame of a resize and of a sidebar that opens", async () => {
    const { rerender } = await joined({ sidebar: 48 });
    for (const sidebar of [90, 140, 200, 256, 180, 48]) {
      await rerender({ sidebar });
      await painted();
      await painted();
      onTheReading();
    }
    for (const width of [1300, 1100, 900, 1440]) {
      await page.viewport(width, 1000);
      await settled();
      onTheReading();
    }
  });

  it("moves to a new reading", async () => {
    await joined();
    const { x } = strokeAt("end");
    const mills = Math.floor(store.now / MINUTE) * MINUTE;
    store.entries = [{ _id: "new", type: "sgv", mills, sgv: 240 }] as never;
    summary.current = { mills, sgv: 240, status: GlucoseStatus.High, delta: 9 };

    await vi.waitFor(() => {
      expect(strokeAt("end").x).toBeGreaterThan(x + 2);
      onTheReading();
    });
    await vi.waitFor(() =>
      expect(layer()!.querySelector("g")!.style.getPropertyValue("--field")).toBe(
        "var(--glucose-field-high)"
      )
    );
  });

  it.each([0, 30])(
    "stays on the reading before a new one until the chart draws that, with a forecast of %i minutes",
    async (forecast) => {
      settings.algorithm.prediction.enabled = forecast > 0;
      await joined({ second: 20, age: 5 });
      const stroke = () => layer()!.querySelector(".stroke")!.getAttribute("d");
      const color = (name: string) =>
        layer()!.querySelector<SVGGElement>("g")!.style.getPropertyValue(name);
      const before = stroke();
      vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
      try {
        const mills = store.now - 10_000;
        store.entries = [...store.entries, { _id: "new", type: "sgv", mills, sgv: 240 }] as never;
        summary.current = { mills, sgv: 240, status: GlucoseStatus.High, delta: 9 };
        for (let i = 0; i < 60 && color("--field") !== "var(--glucose-field-high)"; i++)
          await painted();
        expect(color("--field")).toBe("var(--glucose-field-high)");
        expect(color("--point-light"), "the point keeps the range of its reading").toBe(
          "var(--glucose-in-range)"
        );

        for (let i = 0; i < 4; i++) {
          vi.advanceTimersByTime(PAIR_HOLD_MS);
          await settled();
          expect(shows()).toBe(true);
          expect(stroke()).toBe(before);
        }

        store.now += 41_000;
        for (let i = 0; i < 60 && stroke() === before; i++) await painted();
        await settled();
        onTheReading();
        expect(stroke()).not.toBe(before);
        expect(color("--point-light")).toBe("var(--glucose-high)");
      } finally {
        vi.useRealTimers();
      }
    }
  );

  it("ends on a new reading at once when the chart draws it within its minute", async () => {
    // The server's readings reach into the running minute, and a forecast makes room for them.
    const { rerender } = await joined({ second: 20, age: 5 });
    const mills = store.now - 10_000;
    store.entries = [...store.entries, { _id: "new", type: "sgv", mills, sgv: 131 }] as never;
    summary.current = { mills, sgv: 131, status: GlucoseStatus.High, delta: 1 };
    await rerender({ data: { ...pageData, initialChartData: chartOf(mills) } });

    await vi.waitFor(() => {
      expect(newestDrawn().x - drawnReadings().at(-2)!.x).toBeGreaterThan(2);
      onTheReading();
      expect(pointColor()).toBe("var(--glucose-high)");
    });
  });

  it.each([0, 30])(
    "has a range's color at the point when the page opens in the reading's minute, forecast %i",
    async (forecast) => {
      settings.algorithm.prediction.enabled = forecast > 0;
      await dashboard({ second: 20, age: 1 / 6 });
      // Without a forecast the time axis ends before the new reading, which is then cut off.
      await vi.waitFor(() => onTheReading(drawnReadings().at(forecast > 0 ? -1 : -2)));
      expect(pointColor()).toBe("var(--glucose-in-range)");
    }
  );

  it("does not wait on a reading from before a pause", async () => {
    await joined({ second: 20, age: 61 });
    const newest = store.now + 60 * MINUTE - 10_000;
    store.now += 60 * MINUTE;
    store.entries = Array.from({ length: 13 }, (_, i) => ({
      _id: `late-${i}`,
      type: "sgv",
      mills: newest - i * 5 * MINUTE,
      sgv: 120 + i,
    })) as never;
    summary.current = { mills: newest, sgv: 120, status: GlucoseStatus.InRange, delta: 1 };

    await settled();
    await vi.waitFor(() => onTheReading());
    expect(pointColor()).toBe("var(--glucose-in-range)");
  });

  it("does not remember, in a window made wide again, what the field showed before", async () => {
    await joined({ second: 20, age: 5 });
    await page.viewport(767, 1000);
    await vi.waitFor(() => expect(fieldCell()).toBeNull());
    const mills = store.now - 10_000;
    store.entries = [
      ...store.entries,
      { _id: "between", type: "sgv", mills: mills - 2 * MINUTE, sgv: 180 },
      { _id: "new", type: "sgv", mills, sgv: 118 },
    ] as never;
    summary.current = { mills, sgv: 118, status: GlucoseStatus.InRange, delta: 2 };
    await page.viewport(1440, 1000);
    await vi.waitFor(() => onTheReading());
  });

  it("ends on the field's reading when another sensor has a newer one, seconds apart", async () => {
    await joined({ second: 50, age: 5 });
    const { mills } = store.entries[0]!;
    store.entries = [
      ...store.entries,
      { _id: "other", type: "sgv", mills: mills! + 40_000, sgv: 210 },
    ] as never;
    await vi.waitFor(() => {
      const [current, other] = drawnReadings().slice(-2);
      expect(current!.y - other!.y, "both are drawn").toBeGreaterThan(20);
      onTheReading(current);
    });
    await settled();
    onTheReading(drawnReadings().at(-2));
  });

  it("goes when a zoom leaves the reading out, and comes back with Reset zoom", async () => {
    // Long enough that the ends of the overview's window are apart.
    glucoseChartLookback.current = 24;
    settings.features.display.focusHours = 24;
    await joined({ hours: 47 });
    const drag = async (side: "left" | "right", share: number) => {
      const strip = document.querySelector(".mini-overview-chart .lc-brush-container")!;
      const handle = document.querySelector(`.mini-overview-chart [data-position=${side}]`)!;
      const area = strip.getBoundingClientRect();
      const from = handle.getBoundingClientRect().left + 2;
      const at = (type: string, target: EventTarget, clientX: number) =>
        target.dispatchEvent(
          new PointerEvent(type, {
            bubbles: true,
            button: 0,
            pointerId: 1,
            clientX,
            clientY: area.top + area.height / 2,
          })
        );
      const to = area.left + area.width * share;
      at("pointerdown", handle, from);
      for (const step of [0.5, 1]) {
        at("pointermove", window, from + (to - from) * step);
        await painted();
      }
      at("pointerup", window, to);
    };

    await drag("left", 0.8);
    await expect.element(page.getByText("Zoomed view")).toBeVisible();
    expect(page.getByRole("button", { name: "Reset zoom" }).elements()).toHaveLength(1);
    await settled();
    onTheReading();

    await drag("right", 0.9);
    await vi.waitFor(() => expect(shows()).toBe(false));
    await vi.waitFor(() => expect(getComputedStyle(layer()!).opacity).toBe("0"));
    expect(fieldCell()).not.toBeNull();

    const reset = () => page.getByRole("button", { name: "Reset zoom" });
    (reset().element() as HTMLElement).focus();
    window.dispatchEvent(new Event("beforeprint"));
    await vi.waitFor(() => expect(reset().elements()).toHaveLength(2));
    window.dispatchEvent(new Event("afterprint"));
    await vi.waitFor(() => expect(reset().elements()).toHaveLength(1));
    await vi.waitFor(() => expect(document.activeElement).toBe(reset().element()));
    await reset().click();
    await vi.waitFor(() => onTheReading());
  });

  it("keeps the line on the screen through a moment without a position", async () => {
    await joined();
    await vi.waitFor(() => expect(getComputedStyle(layer()!).opacity).toBe("1"));
    const seen: string[] = [];
    const watch = () => {
      seen.push(getComputedStyle(layer()!).opacity);
      if (seen.length < 20) requestAnimationFrame(watch);
    };
    requestAnimationFrame(watch);
    const path = layer()!.querySelector(".stroke")!.getAttribute("d");
    // The chart has no position while it is not shown.
    const box = card().parentElement!;
    box.style.display = "none";
    await painted();
    expect(layer()!.querySelector(".stroke")!.getAttribute("d")).toBe(path);
    box.style.display = "";
    await vi.waitFor(() => onTheReading());
    await vi.waitFor(() => expect(seen).toHaveLength(20));
    expect(new Set(seen)).toEqual(new Set(["1"]));
  });
});

describe("the states of the joined dashboard", () => {
  it("draws an old reading's line dotted, to a hollow point", async () => {
    await joined({ age: 26, status: GlucoseStatus.Stale });

    expect(fieldCell()!.querySelector<HTMLElement>("[data-tone]")!.dataset.tone).toBe("old");
    const stroke = layer()!.querySelector(".stroke")!;
    expect(getComputedStyle(stroke).strokeDasharray).toBe("2px, 4px");
    expect(strokeAt("start").y).toBeCloseTo(card().getBoundingClientRect().top, 0);
    const point = layer()!.querySelector(".hollow")!;
    expect(getComputedStyle(point).fill).toBe(getComputedStyle(card()).backgroundColor);
    expect(layer()!.querySelector(".drip")).toBeNull();
  });

  it("has no line, and gives the reason on the field, when glucose is not shared", async () => {
    await dashboard({
      age: null,
      data: { effectivePermissions: ["treatments.read"] },
      prepare: (made) => vi.spyOn(made, "readRefused").mockReturnValue(true),
    });

    await expect.element(page.getByTestId("field-word")).toHaveTextContent("Glucose is not shared");
    await settled();
    expect(shows()).toBe(false);
    expect(layer()!.querySelector("path")).toBeNull();
  });

  it("leaves the chart when that stays without the field's reading", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      await dashboard();
      for (let i = 0; i < 60 && !shows(); i++) await painted();
      onTheReading();
      const { mills } = store.entries[0]!;
      store.heldReading = {
        type: "sgv",
        mills: mills! - 7 * MINUTE,
        sgv: 109,
        served: { status: GlucoseStatus.InRange, delta: 1 },
        heldUntil: store.now + 60 * MINUTE,
      } as never;
      await settled();
      expect(shows()).toBe(true);
      vi.advanceTimersByTime(PAIR_HOLD_MS);
      for (let i = 0; i < 60 && shows(); i++) await painted();
      expect(shows()).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it("takes the tour marks of the tile, and leaves the chart its own", async () => {
    await joined();
    const marked = (key: string) => [
      ...document.querySelectorAll<HTMLElement>(`[data-coach~="${key}"]`),
    ];
    for (const key of ["quick-tour.current-bg", "share-tour.reading"])
      expect(marked(key)).toEqual([fieldCell()]);
    for (const key of ["quick-tour.chart", "share-tour.chart"]) {
      expect(marked(key)).toHaveLength(1);
      expect(marked(key)[0]!.contains(plot())).toBe(true);
    }
  });

  it("speaks a new reading in one place", async () => {
    await joined();
    const mills = Math.floor(store.now / MINUTE) * MINUTE;
    store.entries = [{ _id: "new", type: "sgv", mills, sgv: 118 }] as never;
    summary.current = { mills, sgv: 118, status: GlucoseStatus.InRange, delta: 2 };

    await vi.waitFor(() => {
      const spoken = [...document.querySelectorAll("[aria-live], [role=status]")].filter((el) =>
        el.textContent!.includes("118")
      );
      expect(spoken).toHaveLength(1);
      expect(fieldCell()!.contains(spoken[0]!)).toBe(true);
    });
  });

  it.each([
    [[WidgetId.BgDelta], 1],
    [[WidgetId.Tdd, WidgetId.BgDelta], 2 / 3],
    [LAST, 1 / 3],
  ] as [TopWidgetId[], number][])(
    "gives the field the empty columns: %j",
    async (widgets, share) => {
      await joined({ widgets });
      const row = card().getBoundingClientRect().width;
      expect(fieldCell()!.getBoundingClientRect().width / row).toBeCloseTo(share, 1);
    }
  );

  it("stands in one column at a tablet's width, with the field directly on the chart", async () => {
    await page.viewport(768, 1000);
    await joined();
    const field = fieldCell()!.getBoundingClientRect();
    expect(field.width).toBeCloseTo(card().getBoundingClientRect().width, -1);
    expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(768);
  });

  it.each([
    ["reduce", "appear"],
    ["no-preference", "drop"],
  ])("brings the line in with motion %s", async (value, animation) => {
    await cdp().send("Emulation.setEmulatedMedia", {
      features: [{ name: "prefers-reduced-motion", value }],
    });
    onTestFinished(() => void cdp().send("Emulation.setEmulatedMedia", { features: [] }));
    await joined();
    const { animationName } = getComputedStyle(layer()!.querySelector("g")!);
    expect(animationName).toContain(animation);
  });

  it("lets what stands over the chart cover the line", async () => {
    await joined();
    const cover = document.createElement("div");
    cover.className = "absolute inset-0 bg-card";
    layer()!.parentElement!.after(cover);
    onTestFinished(() => cover.remove());
    layer()!.style.pointerEvents = "auto";
    layer()!.querySelector<SVGElement>(".point")!.style.pointerEvents = "auto";
    const { x, y } = strokeAt("end");
    expect(document.elementFromPoint(x, y)).toBe(cover);
  });
});

describe("the bar that the field becomes on scroll", () => {
  const field = () => fieldCell()!.querySelector<HTMLElement>("[data-slot=glucose-field]")!;
  const isBar = () => field().hasAttribute("data-bar");
  const lowerEdge = () => fieldCell()!.getBoundingClientRect().bottom;

  async function scrollTo(y: number) {
    window.scrollTo(0, y);
    await painted();
    await painted();
  }
  beforeEach(() => window.scrollTo(0, 0));
  afterEach(() => window.scrollTo(0, 0));

  it.each([1440, 1024, 768])(
    "keeps the line from its lower edge to the reading until that is under it, %i px",
    async (width) => {
      await page.viewport(width, 700);
      await joined();
      const height = document.documentElement.scrollHeight;
      const seam = card().getBoundingClientRect().top + scrollY;
      let met = 0;
      for (let y = 0; y <= seam + 500; y += 24) {
        await scrollTo(y);
        expect(document.documentElement.scrollHeight).toBe(height);
        expect(card().getBoundingClientRect().top + scrollY).toBeCloseTo(seam, 0);
        const reading = newestDrawn();
        if (reading.y > lowerEdge() + 4) {
          onTheReading();
          expect(strokeAt("start").y).toBeGreaterThanOrEqual(lowerEdge() - 1);
          met++;
        } else if (reading.y < lowerEdge()) expect(shows()).toBe(false);
      }
      expect(met).toBeGreaterThan(8);
      expect(isBar()).toBe(true);
      expect(shows()).toBe(false);

      await scrollTo(0);
      expect(isBar()).toBe(false);
      await vi.waitFor(() => onTheReading());
    }
  );

  it("is above a tooltip of the chart", async () => {
    await joined();
    await scrollTo(card().getBoundingClientRect().top + scrollY + 100);
    expect(isBar()).toBe(true);
    const { left, top, width, height } = plot().getBoundingClientRect();
    const at = { clientX: left + width * 0.75, clientY: lowerEdge() + 30, bubbles: true };
    const under = document.elementFromPoint(at.clientX, at.clientY)!;
    expect(at.clientY).toBeLessThan(top + height);
    for (const type of ["pointerenter", "pointermove"])
      under.dispatchEvent(new PointerEvent(type, at));
    const tooltip = await vi.waitFor(() => {
      const shown = document.querySelector<HTMLElement>(".lc-tooltip-root");
      expect(shown).not.toBeNull();
      return shown!;
    });
    tooltip.style.pointerEvents = "auto";
    const value = fieldCell()!.querySelector("[data-testid=field-value]")!.getBoundingClientRect();
    tooltip.style.position = "fixed";
    Object.assign(tooltip.style, { left: `${value.left - 20}px`, top: "0px" });
    await painted();
    const over = document.elementFromPoint(value.left + 5, value.top + 5)!;
    expect(field().contains(over)).toBe(true);
    const below = document.elementFromPoint(value.left - 10, lowerEdge() + 5);
    expect(tooltip.contains(below), "it is still above the chart").toBe(true);
  });

  it.each([
    [844, 390, LAST],
    [1024, 400, [WidgetId.BgDelta]],
  ] as [number, number, TopWidgetId[]][])(
    "leads down from the bar that a low screen starts with, %i x %i px",
    async (width, height, widgets) => {
      await page.viewport(width, height);
      await joined({ widgets });
      expect(isBar()).toBe(true);
      expect(field().offsetHeight).toBe(44);
      expect(strokeAt("start").x).toBeCloseTo(strokeAt("end").x, 0);
      expect(strokeAt("start").y - lowerEdge()).toBeLessThan(36);
    }
  );

  it("starts the line beside the bar where that is wider than its column", async () => {
    await page.viewport(1024, 700);
    predictionMinutes.current = 240;
    await joined({ sidebar: 256 });
    const { left } = fieldCell()!.getBoundingClientRect();
    await scrollTo(card().getBoundingClientRect().top + scrollY - 30);
    expect(isBar()).toBe(true);
    onTheReading();
    expect(strokeAt("start").x).toBeLessThan(left - 20);
  });

  it("keeps one value on the dashboard beside the tile of the sidebar, and one place that speaks", async () => {
    await joined();
    await scrollTo(600);
    expect(isBar()).toBe(true);
    expect(document.querySelectorAll("[data-testid=field-value]")).toHaveLength(1);
    expect(tile()).toBeNull();
    const reading = store.entries[0]!.sgv;
    store.entries = [{ _id: "new", type: "sgv", mills: store.now, sgv: 118 }] as never;
    summary.current = { mills: store.now, sgv: 118, status: GlucoseStatus.InRange, delta: 2 };
    expect(reading).not.toBe(118);
    await vi.waitFor(() => {
      const spoken = [...document.querySelectorAll("[aria-live], [role=status]")].filter((el) =>
        el.textContent!.includes("118")
      );
      expect(spoken).toHaveLength(1);
      expect(fieldCell()!.contains(spoken[0]!)).toBe(true);
    });
  });

  it.each([
    ["the widget is in another place", 1440, [WidgetId.BgDelta, WidgetId.TirChart, WidgetId.Tdd]],
    ["the widget is left out", 1440, [WidgetId.TirChart, WidgetId.Tdd]],
    ["the window is a phone's", 767, LAST],
  ] as [string, number, TopWidgetId[]][])("is not there while %s", async (_, width, widgets) => {
    await page.viewport(width, 700);
    await dashboard({ widgets });
    await expect.element(page.getByTestId("glucose-plot")).toBeVisible();
    await scrollTo(500);
    expect(document.querySelector("[data-slot=glucose-field]")).toBeNull();
    expect(document.documentElement.style.getPropertyValue("--glucose-bar-height")).toBe("");
    expect(document.documentElement.style.scrollPaddingTop).toBe("");
  });
});

describe("the dashboard of today", () => {
  function apart() {
    expect(layer()).toBeNull();
    expect(fieldCell()).toBeNull();
  }

  /** The chart card as it stands apart: `gap` below the widgets on a wide page, its header on top. */
  function chartApart({ gap }: { gap?: number } = {}) {
    apart();
    const title = page.getByText("Blood glucose", { exact: true }).element();
    expect(title.getBoundingClientRect().top).toBeLessThan(plot().getBoundingClientRect().top);
    if (gap === undefined) return;
    const grid = document.querySelector<HTMLElement>("[data-slot=card]")!.getBoundingClientRect();
    expect(card().getBoundingClientRect().top - grid.bottom).toBe(gap);
  }

  it.each([
    ["another widget is last", [WidgetId.BgDelta, WidgetId.TirChart, WidgetId.Tdd]],
    ["the widget is left out", [WidgetId.TirChart, WidgetId.Tdd]],
    // The grid shows three, so the fourth is not on the page.
    [
      "the widget is past the end of the grid",
      [WidgetId.TirChart, WidgetId.Tdd, WidgetId.Clock, WidgetId.BgDelta],
    ],
  ] as [string, TopWidgetId[]][])("stays while %s", async (_, widgets) => {
    await dashboard({ widgets });
    await expect.element(page.getByTestId("glucose-plot")).toBeVisible();
    await settled();
    chartApart({ gap: 24 });
  });

  it("stays while the chart is turned off", async () => {
    settings.features.widgets = [
      { id: WidgetId.GlucoseChart, enabled: false, placement: WidgetPlacement.Main },
    ];
    await dashboard();
    await vi.waitFor(() => expect(tile()).not.toBeNull());
    apart();
  });

  it("stays until the first reading, and joins when it comes", async () => {
    await dashboard({ age: null });
    await expect.element(page.getByTestId("first-reading-empty-state")).toBeVisible();
    await vi.waitFor(() => expect(tile()).not.toBeNull());
    apart();

    const mills = store.now - 2 * MINUTE;
    store.entries = [{ _id: "first", type: "sgv", mills, sgv: 120 }] as never;
    summary.current = { mills, sgv: 120, status: GlucoseStatus.InRange };
    await vi.waitFor(() => expect(shows()).toBe(true));
  });

  it("stays while it is not known whether there was a reading ever", async () => {
    await dashboard({ age: null, prepare: (made) => (made.currentReadingLoaded = false) });
    await expect.element(page.getByTestId("glucose-plot")).toBeVisible();
    await settled();
    chartApart({ gap: 24 });
  });

  it("is what a window ends in that the server took for a wide one, and the other way round", async () => {
    await page.viewport(390, 1000);
    const narrow = await dashboard({ data: { wideWindow: true } });
    await vi.waitFor(() => chartApart());
    expect(tile()).not.toBeNull();
    await narrow.unmount();

    await page.viewport(1440, 1000);
    await dashboard({ data: { wideWindow: false } });
    await vi.waitFor(() => onTheReading());
  });

  it("stays on a phone, and follows a window that is made wider and narrower", async () => {
    await page.viewport(767, 1000);
    await dashboard();
    await vi.waitFor(() => expect(tile()).not.toBeNull());
    await settled();
    chartApart();

    await page.viewport(768, 1000);
    await vi.waitFor(() => onTheReading());
    expect(tile()).toBeNull();

    await page.viewport(767, 1000);
    await vi.waitFor(() => chartApart());
  });

  it("stays in the Nightscout theme", async () => {
    colorTheme.current = "nightscout";
    await dashboard();
    await expect.element(page.getByTestId("nightscout-chart")).toBeVisible();
    apart();
  });

  it("is what paper gets", async () => {
    await joined();
    window.dispatchEvent(new Event("beforeprint"));
    flushSync();
    chartApart({ gap: 24 });
    window.dispatchEvent(new Event("afterprint"));
    await vi.waitFor(() => onTheReading());
  });
});
