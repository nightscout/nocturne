import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { pendingQuery, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import {
  AlertRuleSeverity,
  GlucoseStatus,
  WidgetId,
  WidgetPlacement,
  type ActiveExcursionResponse,
} from "@nocturne/api-client";
import { transformChartData } from "@nocturne/charts/core";
import type { TopWidgetId } from "#lib/components/dashboard/top-widget-ids.js";

const mocked = vi.hoisted(() => ({
  summary: undefined as unknown,
  settings: undefined as unknown,
  alerts: undefined as unknown,
  acknowledged: [] as unknown[],
  hub: undefined as unknown,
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
  getSetupHub: () => remoteQuery(() => mocked.hub),
  dismissSetupStrip: vi.fn(),
}));
vi.mock("#lib/api/generated/connectorStatus.generated.remote.js", () => ({
  getStatus: () => remoteQuery(() => []),
}));
vi.mock("#lib/api/ui-settings.remote.js", () => ({
  getUiSettings: () => remoteQuery(() => mocked.settings),
}));
vi.mock("#lib/api/generated/alerts.generated.remote.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  getActiveAlerts: () => remoteQuery(() => (mocked.alerts as { active: unknown }).active),
  acknowledgeExcursion: (request: unknown) => {
    mocked.acknowledged.push(request);
    return { updates: () => Promise.resolve() };
  },
}));
vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", () => ({
  getSessionInfo: () => remoteQuery(() => ({ isAuthenticated: true, subjectId: "subject-1" })),
  refreshSession: vi.fn(),
  logoutSession: vi.fn(),
}));
vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

import { page as appPage } from "$app/state";
import {
  colorTheme,
  dashboardTopWidgets,
  predictionMinutes,
} from "#lib/stores/appearance-store.svelte.js";
import { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { dashboardPageData } from "#lib/test-fixtures/dashboard-page-data.js";
import { setDefaultFont } from "#lib/test-utils/default-font.js";
import {
  anyMotion,
  downAndUp,
  expectReadable,
  motion,
  painted,
  scrollPageTo,
  stepTo,
  type KeptPart,
} from "#lib/test-utils/glucose-bar.js";
import Harness from "./PhoneDashboardHarness.test.svelte";

const MINUTE = 60_000;
const LAST: TopWidgetId[] = [WidgetId.TirChart, WidgetId.Tdd, WidgetId.BgDelta];
const root = document.documentElement;

const summary = $state<{ current?: object }>({});
mocked.summary = summary;
const settings = $state({
  features: { display: { focusHours: 3 }, widgets: [] as object[] },
  algorithm: { prediction: { enabled: true } },
});
mocked.settings = settings;
const alerts = $state<{ active: ActiveExcursionResponse[] }>({ active: [] });
mocked.alerts = alerts;
const hub = $state({
  showStrip: true,
  revision: "r1",
  resolvedCount: 3,
  totalCount: 5,
  items: [] as object[],
});
mocked.hub = hub;

/** The route of the page, which the layout follows on a navigation. */
const route = $state({ id: "" });
Object.defineProperty(appPage, "route", { get: () => route });

const all = (selector: string) => [...document.querySelectorAll<HTMLElement>(selector)];
const only = (selector: string) => {
  const found = all(selector);
  expect(found, selector).toHaveLength(1);
  return found[0]!;
};
const bar = () => only('[data-slot="glucose-bar"]');
const field = () => only('[data-slot="glucose-field"]');
const plot = () => only('[data-testid="glucose-plot"]');
const pills = () =>
  all("[data-pill-rail]").filter((rail) => rail.getBoundingClientRect().height > 0);
const line = () => document.querySelector<SVGSVGElement>("[data-testid=reading-line]");
const mobileHeader = () => all("header.fixed");
const top = (element: Element) => element.getBoundingClientRect().top + scrollY;
const menuButtons = () =>
  all("[data-sidebar=trigger]").filter((button) => button.getBoundingClientRect().height > 0);
const sidebar = () => page.getByRole("dialog", { name: "Sidebar" });

let store!: RealtimeStore;

interface Options {
  widgets?: TopWidgetId[];
  /** Minutes since the newest reading; no readings when null. */
  age?: number | null;
  status?: GlucoseStatus;
  permissions?: string[];
  canRead?: boolean;
  loaded?: boolean;
  chart?: boolean;
  routeId?: string;
  onpage?: () => void;
}

async function dashboard({
  widgets = LAST,
  age = 3,
  status = GlucoseStatus.InRange,
  permissions = ["*"],
  canRead = true,
  loaded = true,
  chart = true,
  routeId = "/(authenticated)",
  onpage,
}: Options = {}) {
  route.id = routeId;
  appPage.data = { effectivePermissions: permissions, hasAccount: true, limitTo24Hours: true };
  settings.features.widgets = chart
    ? []
    : [{ id: WidgetId.GlucoseChart, enabled: false, placement: WidgetPlacement.Main }];
  dashboardTopWidgets.hydrate(widgets);
  const now = Date.now();
  const readings =
    age === null
      ? []
      : Array.from({ length: 72 }, (_, i) => ({
          time: now - (age + (71 - i) * 5) * MINUTE,
          sgv: 100 + (i % 40),
        }));
  const newest = readings.at(-1);
  summary.current = newest && { mills: newest.time, sgv: newest.sgv, status, delta: 4 };
  const data = {
    ...dashboardPageData,
    canViewRealtimeData: canRead,
    effectivePermissions: permissions,
    wideWindow: false,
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
  };
  const screen = await render(Harness, {
    layoutData: data,
    data,
    onpage,
    onstore: (made: RealtimeStore) => {
      // The store outlives a test.
      made.heldReading = null;
      made.now = now;
      made.direction = "Flat" as never;
      made.connectionUnavailable = false;
      made.currentReadingLoaded = loaded;
      made.isReady = loaded;
      made.entries = newest
        ? ([
            { _id: "newest", type: "sgv", mills: newest.time, sgv: newest.sgv, direction: "Flat" },
          ] as never)
        : [];
      store = made;
    },
  });
  await document.fonts.ready;
  await painted();
  await painted();
  return screen;
}

beforeEach(async () => {
  localStorage.clear();
  vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue(undefined);
  predictionMinutes.current = 30;
  alerts.active = [];
  mocked.acknowledged = [];
  hub.items = [];
  window.scrollTo(0, 0);
});
afterEach(async () => {
  root.style.fontSize = "";
  colorTheme.current = "nocturne";
  route.id = "";
  appPage.data = {};
  window.scrollTo(0, 0);
  await anyMotion();
  vi.restoreAllMocks();
});

const SCREENS = [
  [320, 568, 16],
  [390, 844, 16],
  [600, 900, 16],
  [767, 1024, 16],
  [667, 375, 16],
  [1151, 800, 24],
] as const;

describe.each(SCREENS)("the dashboard at %i x %i px, default font %i px", (width, height, font) => {
  beforeEach(async () => {
    await setDefaultFont(font);
    await page.viewport(width, height);
  });
  afterEach(() => setDefaultFont(16));

  it("starts with the field, and has the chart directly below it and all else after that", async () => {
    await dashboard();
    await expect.element(page.getByTestId("setup-strip")).toBeVisible();

    const box = bar().getBoundingClientRect();
    expect([box.left, box.top, box.width]).toEqual([0, 0, width]);
    expect(mobileHeader()).toHaveLength(0);
    expect(all("[data-testid=current-glucose-tile]")).toHaveLength(0);
    expect(all("[data-testid=field-value]")).toHaveLength(1);
    expect(root.scrollWidth).toBeLessThanOrEqual(width);

    const card = plot().closest("[data-slot=card]")!;
    expect(top(card)).toBeCloseTo(box.bottom, 0);
    expect(getComputedStyle(card).borderLeftWidth, "no edge below the field").toBe("0px");
    const [rail, ...copies] = pills();
    expect(copies).toHaveLength(0);
    const order = [
      menuButtons()[0]!,
      only('[data-slot="glucose-field"] [role=img]'),
      plot(),
      rail!,
      page.getByText("Blood glucose", { exact: true }).element(),
      page.getByText("You can see the last 24 hours only").element(),
      page.getByTestId("setup-strip").element(),
      page.getByText("Total daily dose").first().element(),
    ];
    for (const [i, element] of order.entries()) {
      if (i === 0) continue;
      const before = order[i - 1]!;
      expect(
        before.compareDocumentPosition(element) & Node.DOCUMENT_POSITION_FOLLOWING,
        `${i} in the order of the page`
      ).toBeTruthy();
      expect(top(element), `${i} on the screen`).toBeGreaterThanOrEqual(top(before) - 30);
    }
  });

  it.each(
    (["no-preference", "reduce"] as const).flatMap((move) =>
      ([100, 200] as const).map((size) => ({ move, size }))
    )
  )(
    "has the menu button and one reading at each step of a scroll: motion $move, text $size %",
    { timeout: 60_000 },
    async ({ move, size }) => {
      await motion(move);
      root.style.fontSize = `${size}%`;
      const parts: KeptPart[] = ["leading", "value", "unit", "arrow", "word", "age"];
      await dashboard();
      await vi.waitFor(() => expect(line()?.dataset.shows).toBe("true"));
      const pageHeight = root.scrollHeight;
      const seam = top(plot());
      for (const y of downAndUp(field().offsetHeight + 120)) {
        await stepTo(y);
        try {
          expectReadable(parts);
          expect(bar().getBoundingClientRect().bottom).toBeGreaterThanOrEqual(55);
          expect(root.scrollHeight).toBe(pageHeight);
          expect(top(plot())).toBeCloseTo(seam, 0);
        } catch (error) {
          (error as Error).message = `at ${y}: ${(error as Error).message}`;
          throw error;
        }
      }
    }
  );

  it("opens the menu at the top of the page and from the bar", async () => {
    await dashboard();
    for (const y of [0, 700]) {
      await scrollPageTo(y);
      const [menu, ...others] = menuButtons();
      expect(others).toHaveLength(0);
      const box = menu!.getBoundingClientRect();
      expect(Math.min(box.width, box.height)).toBeGreaterThanOrEqual(44);
      const at = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
      expect(menu!.contains(at)).toBe(true);
      menu!.click();
      await expect.element(sidebar()).toBeVisible();
      document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
      await expect.element(sidebar()).not.toBeInTheDocument();
    }
  });
});

describe("the field at the top of a phone", () => {
  beforeEach(() => page.viewport(390, 844));

  const word = () => page.getByTestId("field-word");
  async function opensMenu() {
    const [menu, ...others] = menuButtons();
    expect(others).toHaveLength(0);
    menu!.click();
    await expect.element(sidebar()).toBeVisible();
  }

  it.each([
    [
      "glucose is not shared",
      { permissions: ["treatments.read"], canRead: false, age: null, loaded: false },
      "Glucose is not shared",
    ],
    ["there is no reading", { age: null }, "No reading"],
    ["the reading is old", { age: 26, status: GlucoseStatus.Stale }, "Old reading"],
    ["the reading loads", { age: null, loaded: false }, ""],
    ["the chart is off", { chart: false }, "In range"],
  ] as [string, Options, string][])("has the menu button while %s", async (_, options, says) => {
    await dashboard(options);
    await expect.element(word()).toMatchTextContent(says);
    expect(bar().getBoundingClientRect().top).toBe(0);
    await opensMenu();
  });

  it("has the menu button while there is no connection", async () => {
    await dashboard();
    store.connectionUnavailable = true;
    await expect.element(page.getByTestId("field-connection")).toHaveTextContent("No connection");
    await opensMenu();
  });

  it.each([
    ["first", [WidgetId.BgDelta, WidgetId.TirChart, WidgetId.Tdd]],
    ["left out", [WidgetId.TirChart, WidgetId.Tdd]],
    ["the only one", [WidgetId.BgDelta]],
  ] as [string, TopWidgetId[]][])("is there when the widget is %s", async (_, widgets) => {
    await dashboard({ widgets });
    expect(bar().getBoundingClientRect().top).toBe(0);
    await vi.waitFor(() => expect(line()?.dataset.shows).toBe("true"));
    expect(all("[data-testid=current-glucose-tile]")).toHaveLength(0);
    const others = widgets.filter((id) => id !== WidgetId.BgDelta);
    expect(page.getByText("Time in range").elements().length > 0).toBe(others.length > 0);
  });

  it("shows the reading and the Log event button one time where the status values have a row", async () => {
    await page.viewport(600, 900);
    await dashboard({ widgets: [WidgetId.TirChart, WidgetId.Tdd] });
    const shown = String(store.entries[0]!.sgv);
    expect(page.getByText(shown, { exact: true }).elements()).toHaveLength(1);
    const buttons = page.getByRole("button", { name: "Log event" }).elements();
    expect(buttons.filter((button) => button.getBoundingClientRect().height > 0)).toHaveLength(1);
  });

  it("speaks a new reading in one place", async () => {
    await dashboard();
    store.entries = [
      { _id: "new", type: "sgv", mills: store.now, sgv: 187, direction: "Flat" },
    ] as never;
    summary.current = { mills: store.now, sgv: 187, status: GlucoseStatus.High, delta: 9 };
    await vi.waitFor(() => {
      const spoken = all("[aria-live], [role=status]").filter((el) =>
        el.textContent!.includes("187")
      );
      expect(spoken).toHaveLength(1);
      expect(field().contains(spoken[0]!)).toBe(true);
    });
  });

  it.each([
    [390, 100],
    [320, 100],
    [390, 200],
  ])("moves nothing when the reading arrives, %i px, text at %i", async (width, size) => {
    await page.viewport(width, 844);
    root.style.fontSize = `${size}%`;
    await dashboard({ loaded: false, age: null });
    await expect.element(page.getByTestId("glucose-plot")).toBeVisible();
    const places = () => [plot(), pills()[0]!].map(top);
    const before = places();
    const mills = store.now - 2 * MINUTE;
    store.entries = [{ _id: "first", type: "sgv", mills, sgv: 120, direction: "Flat" }] as never;
    summary.current = { mills, sgv: 120, status: GlucoseStatus.InRange, delta: 3 };
    store.currentReadingLoaded = true;
    await expect.element(word()).toHaveTextContent("In range");
    await painted();
    expect(places()).toEqual(before);
  });

  it("keeps the status values when the chart gives way to the wait for the first reading", async () => {
    await dashboard({ age: null });
    await expect.element(page.getByTestId("first-reading-empty-state")).toBeVisible();
    await vi.waitFor(() => expect(pills()).toHaveLength(1));
    expect(all("[data-pill-rail]").filter((rail) => rail.closest("[hidden]"))).toHaveLength(0);
  });

  it("leaves the paper to the widgets", async () => {
    await dashboard();
    await vi.waitFor(() => expect(getComputedStyle(bar().parentElement!).opacity).toBe("1"));
    window.dispatchEvent(new Event("beforeprint"));
    expect(all("[data-testid=current-glucose-tile]")).toHaveLength(1);
    expect(all('[data-slot="glucose-field"]')).toHaveLength(0);
    window.dispatchEvent(new Event("afterprint"));
    await vi.waitFor(() => expect(bar().getBoundingClientRect().top).toBe(0));
  });

  it("goes back to the widgets in a wide window, and to the top again in a narrow one", async () => {
    await dashboard();
    const chart = plot();
    await page.viewport(1024, 844);
    await vi.waitFor(() => expect(top(bar())).toBeGreaterThan(0));
    await vi.waitFor(() => expect(line()?.dataset.shows).toBe("true"));
    expect(menuButtons().filter((button) => bar().contains(button))).toHaveLength(0);
    await page.viewport(390, 844);
    await vi.waitFor(() => expect(bar().getBoundingClientRect().width).toBe(390));
    await vi.waitFor(() => expect(line()?.dataset.shows).toBe("true"));
    expect(plot(), "the chart stays").toBe(chart);
  });
});

describe("the edges of the field", () => {
  it.each([
    [480, 100],
    [600, 125],
    [390, 200],
  ])("are the edges of the page at %i px, text at %i", async (width, size) => {
    await page.viewport(width, 844);
    root.style.fontSize = `${size}%`;
    await dashboard();
    for (const y of [0, 700]) {
      await scrollPageTo(y);
      const { left, right } = bar().getBoundingClientRect();
      expect([left, right]).toEqual([0, width]);
    }
    await scrollPageTo(0);
    expect(bar().getBoundingClientRect().top).toBe(0);
  });
});

describe("the header of a phone", () => {
  beforeEach(() => page.viewport(390, 844));

  it("stays on every other page", async () => {
    await dashboard({ routeId: "/(authenticated)/calendar" });
    expect(mobileHeader()).toHaveLength(1);
    expect(root.style.getPropertyValue("--mobile-header-offset")).toBe("3.5rem");
  });

  it("stays in the Nightscout theme", async () => {
    colorTheme.current = "nightscout";
    await dashboard();
    expect(mobileHeader()).toHaveLength(1);
    expect(all('[data-slot="glucose-field"]')).toHaveLength(0);
  });

  it("comes back when the person leaves the dashboard, and goes when they return", async () => {
    const screen = await dashboard();
    await scrollPageTo(700);
    route.id = "/(authenticated)/calendar";
    await screen.rerender({ elsewhere: true });
    await expect.element(page.getByText("Another page")).toBeVisible();
    expect(mobileHeader()).toHaveLength(1);
    expect(root.style.getPropertyValue("--mobile-header-offset")).toBe("3.5rem");
    expect(root.style.getPropertyValue("--glucose-bar-height")).toBe("");

    route.id = "/(authenticated)";
    await screen.rerender({ elsewhere: false });
    await vi.waitFor(() => expect(all('[data-slot="glucose-field"]')).toHaveLength(1));
    expect(mobileHeader()).toHaveLength(0);
    expect(root.style.getPropertyValue("--mobile-header-offset")).toBe("");
  });

  it("stands in for the field when the dashboard fails to render", async () => {
    let fails = true;
    await dashboard({
      onpage: () => {
        if (fails) throw new Error("no dashboard");
      },
    });
    await expect.element(page.getByText("An error occurred")).toBeVisible();
    expect(menuButtons()).toHaveLength(1);
    menuButtons()[0]!.click();
    await expect.element(sidebar()).toBeVisible();
    document.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape", bubbles: true }));
    await expect.element(sidebar()).not.toBeInTheDocument();

    fails = false;
    await page.getByRole("button", { name: "Retry" }).click();
    await vi.waitFor(() => expect(bar().getBoundingClientRect().top).toBe(0));
    expect(mobileHeader()).toHaveLength(0);
    expect(menuButtons()).toHaveLength(1);
  });

  it("takes no room above the dashboard", async () => {
    await dashboard();
    expect(root.style.getPropertyValue("--mobile-header-offset")).toBe("");
  });
});

describe("an alarm on the dashboard", () => {
  const alarm = (id = "e"): ActiveExcursionResponse => ({
    id,
    ruleName: "Very low glucose",
    severity: AlertRuleSeverity.Warning,
    startedAt: new Date().toISOString(),
    acknowledgesForEveryone: true,
    activeInstances: [{ id: "i" }],
  });
  const alertBar = () => only('[data-slot="alert-bar"]');
  const answers = () => all("[data-answer] button").filter((it) => it.offsetHeight > 0);
  const seenAt = (element: Element) => {
    const { left, top, width, height } = element.getBoundingClientRect();
    return document.elementFromPoint(left + width / 2, top + height / 2);
  };

  const cases = (
    [
      [390, 844],
      [667, 375],
      [1440, 900],
      [844, 390],
    ] as const
  ).flatMap(([width, height]) =>
    (["no-preference", "reduce"] as const).flatMap((move) =>
      ([100, 200] as const).map((size) => ({ width, height, move, size }))
    )
  );

  it.each(cases)(
    "is above the glucose at each step of a scroll, $width x $height px, motion $move, text $size %",
    { timeout: 60_000 },
    async ({ width, height, move, size }) => {
      await page.viewport(width, height);
      await motion(move);
      root.style.fontSize = `${size}%`;
      alerts.active = [alarm()];
      await dashboard();
      await expect.element(page.getByText("Very low glucose").first()).toBeVisible();
      await vi.waitFor(() => expect(line()?.dataset.shows).toBe("true"));
      await vi.waitFor(() => expect(answers()[0]!.ariaDisabled).not.toBe("true"));
      const seam = top(plot());
      const end = top(bar()) + bar().offsetHeight + 160;
      const stops = downAndUp(end).filter((_, i) => i % 2 === 0);
      for (const y of stops) {
        await stepTo(y);
        await painted();
        const alarmBox = alertBar().getBoundingClientRect();
        try {
          expect(answers()).toHaveLength(1);
          expect(answers()[0]!.contains(seenAt(answers()[0]!))).toBe(true);
          expect(bar().getBoundingClientRect().bottom).toBeGreaterThan(alarmBox.bottom + 40);
          const value = only("[data-testid=field-value]").getBoundingClientRect();
          expect(value.top).toBeGreaterThanOrEqual(alarmBox.bottom - 0.5);
          expect(top(plot())).toBeCloseTo(seam, 0);
        } catch (error) {
          (error as Error).message = `at ${y}: ${(error as Error).message}`;
          throw error;
        }
      }
      await stepTo(end);
      answers()[0]!.click();
      await vi.waitFor(() =>
        expect(mocked.acknowledged).toEqual([{ excursionId: "e", request: {} }])
      );
    }
  );

  it("has the menu button, and a line that starts at the glucose bar", async () => {
    await page.viewport(390, 844);
    alerts.active = [alarm()];
    await dashboard();
    await scrollPageTo(300);
    await painted();
    expect(bar().getBoundingClientRect().bottom).toBeCloseTo(49 + 56, 0);
    const layer = line()!.querySelector<SVGGElement>("g")!.getBoundingClientRect();
    expect(layer.top).toBeGreaterThanOrEqual(49 + 56 - 2);
    menuButtons()[0]!.click();
    await expect.element(sidebar()).toBeVisible();
  });

  it("moves the glucose bar when it comes and when it ends, with no scroll", async () => {
    await page.viewport(390, 844);
    await dashboard();
    await scrollPageTo(700);
    expect(bar().getBoundingClientRect().bottom).toBeCloseTo(56, 0);
    alerts.active = [alarm()];
    await vi.waitFor(() => expect(bar().getBoundingClientRect().bottom).toBeCloseTo(49 + 56, 0));
    expectReadable(["leading", "value", "unit", "arrow", "word", "age"], 49);
    alerts.active = [];
    await vi.waitFor(() => expect(bar().getBoundingClientRect().bottom).toBeCloseTo(56, 0));
  });

  it("moves the glucose bar when the keyboard opens it, with no scroll", async () => {
    await page.viewport(390, 844);
    alerts.active = [alarm()];
    await dashboard();
    await scrollPageTo(700);
    const closed = alertBar().getBoundingClientRect().bottom;
    const answer = alertBar().querySelector<HTMLElement>("[data-answer] button")!;
    await userEvent.keyboard("{Shift}");
    answer.focus();
    await vi.waitFor(() =>
      expect(alertBar().getBoundingClientRect().bottom).toBeGreaterThan(closed + 20)
    );
    const { bottom } = alertBar().getBoundingClientRect();
    await vi.waitFor(() =>
      expect(bar().getBoundingClientRect().bottom).toBeCloseTo(bottom + 56, 0)
    );
    expectReadable(["leading", "value", "unit", "arrow", "word", "age"], bottom);
  });

  it.each([120, 200, 280])(
    "gives the glucose field its form at once when the keyboard opens it at %i px",
    async (y) => {
      await page.viewport(390, 844);
      alerts.active = [alarm()];
      await dashboard();
      await scrollPageTo(y);
      await userEvent.keyboard("{Shift}");
      alertBar().querySelector<HTMLElement>("[data-answer] button")!.focus();
      await vi.waitFor(() => expect(alertBar().hasAttribute("data-held")).toBe(true));
      await painted();
      await painted();
      const shape = () => [
        root.style.scrollPaddingTop,
        bar().hasAttribute("data-stuck"),
        bar().querySelector("[data-part=value]")!.getBoundingClientRect().height,
      ];
      const before = shape();
      window.dispatchEvent(new Event("scroll"));
      await painted();
      await painted();
      expect(shape()).toEqual(before);
    }
  );

  it("stays below the header of another page, and goes up with it", async () => {
    await page.viewport(390, 844);
    alerts.active = [alarm()];
    const screen = await dashboard({ routeId: "/(authenticated)/calendar" });
    await screen.rerender({ elsewhere: false });
    await scrollPageTo(400);
    await scrollPageTo(380);
    await vi.waitFor(() => expect(alertBar().getBoundingClientRect().bottom).toBeCloseTo(105, 0));
    await scrollPageTo(500);
    await vi.waitFor(() => expect(alertBar().getBoundingClientRect().bottom).toBeCloseTo(49, 0));
  });
});

describe("the notice that some alerts are not sent", () => {
  const notSent = {
    key: "Alerts",
    state: "Open",
    alertsProblem: { cause: "Stopped", notSent: true, ruleName: "Night low" },
  };
  const notices = () => page.getByText("Some alerts are not sent").elements();

  it("is above the glucose of a phone, one time, and goes when it is no longer true", async () => {
    await page.viewport(390, 844);
    hub.items = [notSent];
    alerts.active = [
      {
        id: "e",
        ruleName: "Low",
        startedAt: new Date().toISOString(),
        acknowledgesForEveryone: true,
      },
    ];
    await dashboard();
    await vi.waitFor(() => expect(notices()).toHaveLength(1));
    const notice = page.getByTestId("setup-strip").element().getBoundingClientRect();
    expect([notice.left, notice.width]).toEqual([0, 390]);
    expect(notice.top).toBeCloseTo(
      only('[data-slot="alert-bar"]').getBoundingClientRect().bottom,
      0
    );
    expect(bar().getBoundingClientRect().top).toBeCloseTo(notice.bottom, 0);
    expect(page.getByText("3 of 5 set up").elements()).toHaveLength(0);

    hub.items = [];
    await vi.waitFor(() => expect(notices()).toHaveLength(0));
    const rest = page.getByText("3 of 5 set up").element();
    expect(top(rest)).toBeGreaterThan(top(plot()));
  });

  it("is where it was on a wide window", async () => {
    await page.viewport(1440, 900);
    hub.items = [notSent];
    await dashboard();
    await vi.waitFor(() => expect(notices()).toHaveLength(1));
    expect(top(notices()[0]!)).toBeGreaterThan(top(pills()[0]!));
    expect(top(notices()[0]!)).toBeLessThan(top(plot()));
  });
});
