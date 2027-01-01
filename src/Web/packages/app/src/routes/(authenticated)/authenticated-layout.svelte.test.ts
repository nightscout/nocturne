import { render } from "vitest-browser-svelte";
import type { ComponentProps } from "svelte";
import { page } from "vitest/browser";
import { flushSync } from "svelte";
import { describe, it, expect, beforeEach, afterEach, vi, onTestFinished } from "vitest";
import { GlucoseStatus } from "@nocturne/api-client";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

let expiresAt: string | undefined;

const navigation = vi.hoisted(() => ({
  invalidate: vi.fn(async (_key: string) => {}),
  afterNavigate: vi.fn((_callback: () => void) => {}),
}));

const shell = vi.hoisted(() => ({ probe: vi.fn() }));

vi.mock("#lib/api/shell-session.remote.js", () => ({
  getShellSession: () => createQueryResource(shell.probe),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  ...navigation,
}));

vi.mock("#routes/(unauthenticated)/auth/auth.remote.js", () => ({
  getSessionInfo: () =>
    remoteQuery(() => ({
      isAuthenticated: true,
      subjectId: "subject-1",
      name: "Test User",
      roles: [],
      permissions: [],
      expiresAt,
    })),
  refreshSession: remoteCommand(async () => ({ success: true, expiresAt })),
  logoutSession: remoteCommand(async () => ({ success: true })),
}));

vi.mock("#lib/stores/current-glucose-status.svelte.js", async (importOriginal) => {
  const original =
    await importOriginal<typeof import("#lib/stores/current-glucose-status.svelte.js")>();
  return { ...original, keepSummaryFresh: vi.fn(original.keepSummaryFresh) };
});

import AuthenticatedLayoutHarness from "./AuthenticatedLayoutHarness.test.svelte";
import SettingsLayout from "./settings/+layout.svelte";
import InitOrderProbe, { probe } from "./InitOrderProbe.test.svelte";
import StickyBarProbe from "./StickyBarProbe.test.svelte";
import ShareTourProbe from "./ShareTourProbe.test.svelte";
import NavigationProbe, { navigationProbe } from "./NavigationProbe.test.svelte";
import type { ShellSession } from "#lib/utils/shell-session.js";
import { AuthStore } from "#lib/stores/auth-store.svelte.js";
import { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { keepSummaryFresh } from "#lib/stores/current-glucose-status.svelte.js";
import { getTitleFaviconService } from "#lib/services/title-favicon-service.svelte.js";
import ToolsLayout from "./tools/+layout.svelte";
import { EngineHost } from "water-ui";
import { illustrations } from "#lib/stores/illustrations.svelte.js";
import * as appState from "$app/state";
import { SHELL_DATA_KEY, SHELL_REVALIDATE_INTERVAL_MS } from "#lib/constants/shell-data.js";
import { createQueryResource } from "#lib/test-stubs/remote-resource.js";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";
import { IDLE_TIMEOUT_MS } from "#lib/utils/when-idle.js";
import { authInterceptorState } from "#lib/api/auth-interceptor.js";

const BASE = new Date("2026-09-21T12:00:00Z").getTime();

// The navigation stub's `pushState` adds no history entry, so the `back()` that takes a coach
// overlay's entry off again would leave the test page.
window.history.back = () => {};

// A tenantless host keeps the tenant-scoped surfaces (alerts, membership
// requests, the backup sign-in prompt) unmounted, leaving only the shell.
type LayoutData = ComponentProps<typeof AuthenticatedLayoutHarness>["data"];

function layoutData(overrides: Partial<LayoutData> = {}): LayoutData {
  return {
    opening: null,
    reportTimeZone: null,
    tenantless: true,
    dataSourceLabels: [],
    regionEnergyUnits: null,
    isAuthenticated: true,
    hasAccount: true,
    isShareHost: false,
    isWrappedHost: false,
    canViewRealtimeData: false,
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
    tenantSlug: null,
    baseDomain: null,
    guestExpiresAt: null,
    nextResetAt: null,
    nextVisitorResetAt: null,
    demoKind: null,
    lastSignIn: null,
    identityOffer: null,
    dashboardSlugs: [],
    effectivePermissions: [],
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
    ...overrides,
  };
}

describe("authenticated layout", () => {
  beforeEach(() => {
    vi.spyOn(EngineHost.prototype, "warm").mockResolvedValue(true);
    document.cookie = "IsAuthenticated=true; path=/";
    expiresAt = new Date(BASE + 2 * 60 * 1000).toISOString();
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(BASE);
  });

  afterEach(() => {
    vi.useRealTimers();
    setTabHidden(false);
    navigation.invalidate.mockClear();
    navigation.afterNavigate.mockClear();
    shell.probe.mockReset();
    vi.restoreAllMocks();
  });

  it("shows a guest session its own countdown", async () => {
    await render(AuthenticatedLayoutHarness, {
      props: {
        data: layoutData({
          isGuestSession: true,
          guestExpiresAt: new Date(BASE + 2 * 60 * 1000).toISOString(),
        }),
      },
    });

    await expect.element(page.getByText("Guest access")).toBeVisible();
  });

  it("opens a guest's visit with the guest tour, on the countdown", async () => {
    localStorage.clear();
    await render(AuthenticatedLayoutHarness, {
      props: {
        data: layoutData({
          isGuestSession: true,
          guestExpiresAt: new Date(BASE + 2 * 60 * 1000).toISOString(),
        }),
      },
    });

    await expect.element(page.getByRole("dialog", { name: "Read-only access" })).toBeVisible();
  });

  it.each([
    { shares: "glucose", scopes: ["glucose.read"], toured: true },
    { shares: "treatments alone", scopes: ["treatments.read"], toured: false },
  ])("starts the tour of a share of $shares: $toured", async ({ scopes, toured }) => {
    localStorage.clear();
    await render(AuthenticatedLayoutHarness, {
      props: {
        data: layoutData({
          isAuthenticated: false,
          hasAccount: false,
          user: null,
          isShareHost: true,
          effectivePermissions: scopes,
        }),
        section: ShareTourProbe,
      },
    });
    const tip = page.getByRole("dialog", { name: "Newest reading" });

    if (toured) {
      await expect.element(tip).toBeVisible();
    } else {
      await expect.element(page.getByText("page content")).toBeVisible();
      // Past the coach's 500 ms settle delay.
      await new Promise((resolve) => setTimeout(resolve, 1500));
      expect(tip.elements()).toHaveLength(0);
    }
  });

  it.each([
    {
      who: "a signed-out viewer",
      overrides: { isAuthenticated: false, user: null },
      guest: false,
    },
    {
      who: "a guest",
      overrides: {
        isGuestSession: true,
        guestExpiresAt: new Date(BASE + 2 * 60 * 1000).toISOString(),
      },
      guest: true,
    },
  ])(
    "exempts $who from the sign-in redirect only when it is a guest",
    async ({ overrides, guest }) => {
      authInterceptorState.setGuestSession(!guest);

      await render(AuthenticatedLayoutHarness, {
        props: { data: layoutData(overrides) },
      });

      await expect.poll(() => authInterceptorState.isGuestSession).toBe(guest);
    }
  );

  it.each([
    { name: "a top-level page", section: undefined },
    { name: "a settings page", section: SettingsLayout },
    { name: "a tools page", section: ToolsLayout },
  ])("gives $name exactly one main landmark", async ({ section }) => {
    await render(AuthenticatedLayoutHarness, {
      props: { data: layoutData(), section },
    });

    await expect.element(page.getByRole("main").getByText("page content")).toBeVisible();
    expect(page.getByRole("main").elements()).toHaveLength(1);
  });

  describe("banner strip", () => {
    const stripOf = () => document.querySelector<HTMLElement>("[data-slot=banner]")!.parentElement!;
    const barTop = () => page.getByTestId("sticky-bar").element().getBoundingClientRect().top;

    async function renderWithBackupPrompt() {
      await render(AuthenticatedLayoutHarness, {
        props: {
          data: layoutData({ tenantless: false, showBackupSignInPrompt: true }),
          section: StickyBarProbe,
        },
      });
      await expect.element(page.getByText("Add a backup way to sign in")).toBeVisible();
    }

    const original = [window.innerWidth, window.innerHeight] as const;

    afterEach(async () => {
      window.scrollTo(0, 0);
      await page.viewport(original[0], original[1]);
    });

    it("scrolls away on a phone and leaves a sticky bar under the mobile header", async () => {
      await page.viewport(360, 640);
      await renderWithBackupPrompt();
      const headerBottom = 3.5 * parseFloat(getComputedStyle(document.documentElement).fontSize);

      expect(getComputedStyle(stripOf()).position).toBe("static");

      window.scrollTo(0, 1000);
      await vi.waitFor(() => expect(window.scrollY).toBeGreaterThan(500));

      expect(barTop()).toBeCloseTo(headerBottom, 0);
    });

    it("pins above a sticky bar from the md breakpoint", async () => {
      await page.viewport(1024, 768);
      await renderWithBackupPrompt();

      expect(getComputedStyle(stripOf()).position).toBe("sticky");

      window.scrollTo(0, 1000);
      await vi.waitFor(() => expect(window.scrollY).toBeGreaterThan(500));

      expect(stripOf().getBoundingClientRect().top).toBe(0);
      expect(barTop()).toBeCloseTo(stripOf().getBoundingClientRect().height, 0);
    });

    it.each([360, 1024])("keeps a sticky bar below the glucose bar, %i px wide", async (width) => {
      await page.viewport(width, 700);
      await renderWithBackupPrompt();
      window.scrollTo(0, 1000);
      await vi.waitFor(() => expect(window.scrollY).toBeGreaterThan(500));
      const without = barTop();
      document.documentElement.style.setProperty("--glucose-bar-height", "44px");
      onTestFinished(() => {
        document.documentElement.style.removeProperty("--glucose-bar-height");
      });
      expect(barTop()).toBeCloseTo(without + 44, 0);
    });
  });

  describe("sidebar", () => {
    const original = [window.innerWidth, window.innerHeight] as const;
    const sidebarState = () =>
      document.querySelector<HTMLElement>("[data-slot=sidebar]")?.dataset.state;

    afterEach(async () => {
      await page.viewport(original[0], original[1]);
    });

    it("starts collapsed when the browser last left it collapsed", async () => {
      await page.viewport(1024, 768);
      await render(AuthenticatedLayoutHarness, {
        props: { data: layoutData({ sidebarOpen: false }) },
      });
      await expect.element(page.getByText("page content")).toBeVisible();

      expect(sidebarState()).toBe("collapsed");
    });

    it("starts expanded when the browser last left it open", async () => {
      await page.viewport(1024, 768);
      await render(AuthenticatedLayoutHarness, {
        props: { data: layoutData({ sidebarOpen: true }) },
      });
      await expect.element(page.getByText("page content")).toBeVisible();

      expect(sidebarState()).toBe("expanded");
    });

    it("remembers a toggle for a year", async () => {
      await page.viewport(1024, 768);
      const written: string[] = [];
      const cookie = Object.getOwnPropertyDescriptor(Document.prototype, "cookie")!;
      vi.spyOn(document, "cookie", "set").mockImplementation((value: string) => {
        written.push(value);
        cookie.set!.call(document, value);
      });
      await render(AuthenticatedLayoutHarness, {
        props: { data: layoutData({ sidebarOpen: true }) },
      });
      await expect.element(page.getByText("page content")).toBeVisible();

      window.dispatchEvent(new KeyboardEvent("keydown", { key: "b", ctrlKey: true }));

      await vi.waitFor(() => expect(sidebarState()).toBe("collapsed"));
      expect(written).toContain("sidebar:state=false; path=/; max-age=31536000");
      document.cookie = "sidebar:state=; path=/; max-age=0";
    });
  });

  it("loads the command palette on its first toggle", async () => {
    await render(AuthenticatedLayoutHarness, { props: { data: layoutData() } });
    await expect.element(page.getByText("page content")).toBeVisible();

    const search = page.getByPlaceholder("Search commands...");
    expect(search.elements()).toHaveLength(0);

    window.dispatchEvent(new KeyboardEvent("keydown", { key: "k", ctrlKey: true }));

    await expect.element(search).toBeVisible();

    // Closed before teardown: left open, its command list throws once the next test mounts.
    window.dispatchEvent(new KeyboardEvent("keydown", { key: "k", ctrlKey: true }));
    await expect.element(search).not.toBeInTheDocument();
  });

  it("loads the join welcome only for an arrival carrying its marker", async () => {
    appState.page.url = new URL("http://localhost/") as typeof appState.page.url;
    const { unmount } = await render(AuthenticatedLayoutHarness, {
      props: { data: layoutData({ tenantless: false }) },
    });
    await expect.element(page.getByText("page content")).toBeVisible();
    expect(page.getByTestId("join-welcome").elements()).toHaveLength(0);
    unmount();

    appState.page.url = new URL("http://localhost/?welcome=1") as typeof appState.page.url;
    appState.page.shallow = null;
    Object.assign(appState.page.data, { effectivePermissions: ["glucose.read"] });
    await render(AuthenticatedLayoutHarness, {
      props: { data: layoutData({ tenantless: false }) },
    });

    await expect.element(page.getByTestId("join-welcome")).toBeVisible();
    appState.page.url = new URL("http://localhost") as typeof appState.page.url;
    delete appState.page.data.effectivePermissions;
  });

  it("starts the realtime store before the page beneath it initialises", async () => {
    probe.initializeCalls = 0;
    probe.seenAtInit = -1;
    const initialize = vi
      .spyOn(RealtimeStore.prototype, "initialize")
      .mockImplementation(async () => {
        probe.initializeCalls++;
      });

    await render(AuthenticatedLayoutHarness, {
      props: {
        data: layoutData({ tenantless: false, canViewRealtimeData: true }),
        section: InitOrderProbe,
      },
    });

    await expect.element(page.getByText("page content")).toBeVisible();
    expect(probe.seenAtInit).toBe(1);
    initialize.mockRestore();
  });

  it("tells the realtime store whether the reader may see live data as that changes", async () => {
    const initialize = vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();
    const seeing = (canViewRealtimeData: boolean) =>
      layoutData({ tenantless: false, canViewRealtimeData });

    const screen = await render(AuthenticatedLayoutHarness, { props: { data: seeing(true) } });
    const store = initialize.mock.contexts.at(-1) as RealtimeStore;
    expect(store.awaitsFirstRead("boluses")).toBe(true);

    await screen.rerender({ data: seeing(false) });
    expect(store.awaitsFirstRead("boluses")).toBe(false);
  });

  it("gives the realtime store the reader's scopes as they change", async () => {
    const initialize = vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();
    const withScopes = (effectivePermissions: string[]) =>
      layoutData({ tenantless: false, canViewRealtimeData: true, effectivePermissions });

    const screen = await render(AuthenticatedLayoutHarness, {
      props: { data: withScopes(["alerts.read"]) },
    });
    const store = initialize.mock.contexts.at(-1) as RealtimeStore;
    expect(store.grantedScopes()).toEqual(["alerts.read"]);

    await screen.rerender({ data: withScopes(["alerts.readwrite"]) });
    expect(store.grantedScopes()).toEqual(["alerts.readwrite"]);
  });

  it.each([
    { host: "a tenant host", isShareHost: false, scopes: [], kept: true },
    { host: "a share of glucose", isShareHost: true, scopes: ["glucose.read"], kept: true },
    { host: "a share of devices", isShareHost: true, scopes: ["devices.read"], kept: true },
    { host: "a share of alerts alone", isShareHost: true, scopes: ["alerts.read"], kept: false },
  ])("keeps the summary fresh: $kept on $host", async ({ isShareHost, scopes, kept }) => {
    vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();
    vi.mocked(keepSummaryFresh).mockClear();

    await render(AuthenticatedLayoutHarness, {
      props: {
        data: layoutData({ canViewRealtimeData: true, isShareHost, effectivePermissions: scopes }),
      },
    });

    expect(keepSummaryFresh).toHaveBeenCalledTimes(1);
    expect(vi.mocked(keepSummaryFresh).mock.lastCall?.[1]()).toBe(kept);
  });

  describe("engine warm-up", () => {
    const warm = () => vi.mocked(EngineHost.prototype.warm);

    beforeEach(() => {
      vi.useFakeTimers({
        toFake: ["setTimeout", "clearTimeout", "setInterval", "clearInterval", "Date"],
      });
      // Idle callbacks run as microtasks, so the test pins the layout's own deferral and reads no real clock.
      const cancelledIdle = new Set<number>();
      let idleHandles = 0;
      vi.stubGlobal("requestIdleCallback", (callback: () => void) => {
        const handle = ++idleHandles;
        queueMicrotask(() => {
          if (!cancelledIdle.has(handle)) callback();
        });
        return handle;
      });
      vi.stubGlobal("cancelIdleCallback", (handle: number) => cancelledIdle.add(handle));
      vi.setSystemTime(BASE);
      vi.spyOn(performance, "now").mockImplementation(() => Date.now() - BASE);
    });

    afterEach(() => {
      illustrations.current = "animated";
      vi.unstubAllGlobals();
    });

    it("holds the warm-up off for five seconds from navigation", async () => {
      await render(AuthenticatedLayoutHarness, { props: { data: layoutData() } });

      await vi.advanceTimersByTimeAsync(4900);
      expect(warm()).not.toHaveBeenCalled();

      await vi.advanceTimersByTimeAsync(100);
      expect(warm()).toHaveBeenCalledOnce();
    });

    it("waits for the current reading when the page has one", async () => {
      const initialize = vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();

      await render(AuthenticatedLayoutHarness, {
        props: { data: layoutData({ tenantless: false, canViewRealtimeData: true }) },
      });

      await vi.advanceTimersByTimeAsync(20_000);
      expect(warm()).not.toHaveBeenCalled();

      (initialize.mock.contexts[0] as RealtimeStore).currentReadingLoaded = true;
      await vi.advanceTimersByTimeAsync(0);
      expect(warm()).toHaveBeenCalledOnce();
    });

    it("does not warm with illustrations off", async () => {
      illustrations.current = "off";
      await render(AuthenticatedLayoutHarness, { props: { data: layoutData() } });

      await vi.advanceTimersByTimeAsync(20_000);
      expect(warm()).not.toHaveBeenCalled();
    });
  });

  it.each([
    ["shows the document's reading to a viewer of realtime data", true, 104],
    ["keeps the document's reading from a viewer without it", false, undefined],
  ])("%s", async (_, canViewRealtimeData, sgv) => {
    vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();
    vi.mocked(keepSummaryFresh).mockClear();
    const firstReading = { type: "sgv", mills: BASE, sgv: 104, served: {} };
    const firstSummary = { iob: 2, iobKnown: true };
    Object.assign(appState.page.data, { firstReading, firstSummary, servedAt: BASE });
    try {
      await render(AuthenticatedLayoutHarness, {
        props: { data: layoutData({ tenantless: false, canViewRealtimeData }) },
      });

      const [store] = vi.mocked(keepSummaryFresh).mock.calls[0];
      expect((store as RealtimeStore).currentEntry?.sgv).toBe(sgv);
      expect((store as RealtimeStore).firstSummary).toEqual(
        canViewRealtimeData ? firstSummary : null
      );
    } finally {
      for (const key of ["firstReading", "firstSummary", "servedAt"])
        delete appState.page.data[key];
    }
  });

  describe("browser tab", () => {
    const pageTitle = document.title;

    afterEach(() => {
      document.title = pageTitle;
    });

    /** The layout's store, with no reading yet. */
    async function mountStore(): Promise<RealtimeStore> {
      document.title = "Reports";
      const initialize = vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();
      await render(AuthenticatedLayoutHarness, {
        props: { data: layoutData({ tenantless: false, canViewRealtimeData: true }) },
      });
      await expect.element(page.getByText("page content")).toBeVisible();
      const store = initialize.mock.contexts.at(-1) as RealtimeStore;
      store.now = BASE;
      return store;
    }

    function show(
      store: RealtimeStore,
      sgv: number,
      status: GlucoseStatus,
      outsideSensorRange?: string
    ) {
      store.firstReading = {
        type: "sgv",
        mills: BASE,
        sgv,
        direction: "Flat",
        outsideSensorRange,
        served: { status },
      };
      flushSync();
    }

    it.each([
      ["Below", 39, GlucoseStatus.Low, "Nocturne - LOW"],
      ["Above", 401, GlucoseStatus.High, "Nocturne - HIGH"],
    ])(
      "shows a reading %s the range of the sensor as the word",
      async (outsideSensorRange, sgv, status, title) => {
        const store = await mountStore();

        show(store, sgv, status, outsideSensorRange);

        expect(document.title).toBe(title);
      }
    );

    it("gives a reading its age, and no arrow, once it is stale", async () => {
      const store = await mountStore();
      show(store, 110, GlucoseStatus.InRange);
      expect(document.title).toBe("Nocturne - 110 →");

      store.now = BASE + 13 * 60_000;
      flushSync();

      expect(document.title).toBe("Nocturne - 110 - (13m ago)");
    });

    it("keeps an old reading old, with its own age, while it is held for a newer one without a status", async () => {
      const store = await mountStore();
      show(store, 110, GlucoseStatus.InRange);
      store.now = BASE + 14 * 60_000;
      flushSync();
      expect(document.title).toBe("Nocturne - 110 - (14m ago)");

      store.entries = [
        { _id: "a", type: "sgv", mills: BASE + 9 * 60_000, sgv: 130, direction: "Flat" },
      ];
      store.currentReadingLoaded = true;
      flushSync();

      expect(store.currentEntry?.sgv).toBe(130);
      expect(document.title).toBe("Nocturne - 110 - (14m ago)");
    });

    it("keeps the title of the page when there is no reading", async () => {
      const store = await mountStore();

      store.entries = [];
      store.currentReadingLoaded = true;
      flushSync();

      expect(document.title).toBe("Reports");
    });

    it("stops the flash of an urgent reading when the server calls it stale", async () => {
      const store = await mountStore();
      show(store, 45, GlucoseStatus.UrgentLow);
      expect(document.title).toMatch(/VERY LOW - 45$/);

      store.now = BASE + 13 * 60_000;
      show(store, 45, GlucoseStatus.Stale);

      expect(document.title).toBe("Nocturne - 45 - (13m ago)");
    });
  });

  it.each([
    [GlucoseStatus.InRange, 110, "Nocturne - 110 →", false],
    [GlucoseStatus.UrgentLow, 45, /VERY LOW - 45$/, true],
  ])(
    "takes a reading with status %s off the tab when a newest one without a value arrives",
    async (status, sgv, shown, flashes) => {
      const pageTitle = document.title;
      const initialize = vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();
      try {
        await render(AuthenticatedLayoutHarness, {
          props: { data: layoutData({ tenantless: false, canViewRealtimeData: true }) },
        });
        await expect.element(page.getByText("page content")).toBeVisible();
        const store = initialize.mock.contexts.at(-1) as RealtimeStore;
        store.now = BASE;
        store.firstReading = {
          type: "sgv",
          mills: BASE - 5 * 60_000,
          sgv,
          direction: "Flat",
          served: { status },
        };
        flushSync();
        expect(document.title).toMatch(shown);
        expect(getTitleFaviconService().isFlashing).toBe(flashes);

        store.entries = [{ _id: "a", type: "sgv", mills: BASE, sgv: 0, direction: "Flat" }];
        store.currentReadingLoaded = true;

        await expect.poll(() => document.title, { timeout: 8000 }).toMatch(/^Nocturne - --/);
        expect(getTitleFaviconService().isFlashing).toBe(false);
      } finally {
        document.title = pageTitle;
      }
    }
  );

  it("drops the summary of a document from the browser's cache", async () => {
    vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();
    vi.mocked(keepSummaryFresh).mockClear();
    const firstSummary = { iob: 2, iobKnown: true };
    Object.assign(appState.page.data, { firstSummary, servedAt: BASE - 86_400_000 });
    try {
      await render(AuthenticatedLayoutHarness, {
        props: { data: layoutData({ tenantless: false, canViewRealtimeData: true }) },
      });

      const [store] = vi.mocked(keepSummaryFresh).mock.calls[0];
      await vi.waitFor(() => expect((store as RealtimeStore).firstSummary).toBeNull());
    } finally {
      for (const key of ["firstSummary", "servedAt"]) delete appState.page.data[key];
    }
  });

  describe("revalidating the shell data", () => {
    const sameSession: ShellSession = {
      subjectId: "subject-1",
      scopes: [],
      limitTo24Hours: false,
      isGuestSession: false,
      guestExpiresAt: null,
      shareLinkLive: true,
    };

    const shellInvalidations = () =>
      navigation.invalidate.mock.calls.filter(([key]) => key === SHELL_DATA_KEY).length;

    async function mountWith(
      data: Partial<LayoutData> = {},
      section?: ComponentProps<typeof AuthenticatedLayoutHarness>["section"]
    ) {
      shell.probe.mockResolvedValue(sameSession);
      await render(AuthenticatedLayoutHarness, { props: { data: layoutData(data), section } });
      await expect.element(page.getByText("page content")).toBeVisible();
    }

    async function returnToTab() {
      changeTabVisibility(true);
      changeTabVisibility(false);
      await vi.waitFor(() => expect(shell.probe).toHaveBeenCalled());
      await vi.advanceTimersByTimeAsync(0);
    }

    it("leaves the shell data alone when the session still matches", async () => {
      await mountWith();

      await returnToTab();

      expect(shell.probe).toHaveBeenCalledTimes(1);
      expect(shellInvalidations()).toBe(0);
    });

    it.each([
      { name: "a different user signed in", probe: { subjectId: "subject-2" } },
      { name: "the session is gone", probe: { subjectId: null } },
      { name: "the grants changed", probe: { scopes: ["glucose.read"] } },
      { name: "the history clamp changed", probe: { limitTo24Hours: true } },
      {
        name: "the share link was revoked",
        probe: { shareLinkLive: false },
        data: { isShareHost: true },
      },
    ])("invalidates the shell key once when $name", async ({ probe, data }) => {
      await mountWith(data);
      shell.probe.mockResolvedValue({ ...sameSession, ...probe });

      await returnToTab();

      expect(shellInvalidations()).toBe(1);
    });

    it("invalidates when a guest link is revoked", async () => {
      const guestExpiresAt = new Date(BASE + 60 * 60 * 1000).toISOString();
      await mountWith({ user: null, isGuestSession: true, guestExpiresAt });
      shell.probe.mockResolvedValue({
        ...sameSession,
        subjectId: null,
        isGuestSession: false,
      });

      await returnToTab();

      expect(shellInvalidations()).toBe(1);
    });

    it("ignores a failed probe and asks again at the next trigger", async () => {
      await mountWith();
      shell.probe.mockRejectedValueOnce(new Error("502"));

      await returnToTab();
      expect(shellInvalidations()).toBe(0);

      shell.probe.mockResolvedValue({ ...sameSession, subjectId: "subject-2" });
      await returnToTab();

      expect(shellInvalidations()).toBe(1);
    });

    it("does not probe while offline", async () => {
      await mountWith();
      vi.spyOn(navigator, "onLine", "get").mockReturnValue(false);

      changeTabVisibility(true);
      changeTabVisibility(false);
      await vi.advanceTimersByTimeAsync(0);

      expect(shell.probe).not.toHaveBeenCalled();
    });

    it("probes on the interval while the tab is visible", async () => {
      await mountWith();

      await vi.advanceTimersByTimeAsync(SHELL_REVALIDATE_INTERVAL_MS * 2);

      expect(shell.probe).toHaveBeenCalledTimes(2);
    });

    it("does not probe while the tab is hidden", async () => {
      await mountWith();

      changeTabVisibility(true);
      await vi.advanceTimersByTimeAsync(SHELL_REVALIDATE_INTERVAL_MS * 3);

      expect(shell.probe).not.toHaveBeenCalled();
    });

    it("stops probing once the layout is destroyed", async () => {
      shell.probe.mockResolvedValue(sameSession);
      const screen = await render(AuthenticatedLayoutHarness, { props: { data: layoutData() } });
      await expect.element(page.getByText("page content")).toBeVisible();

      screen.unmount();
      await vi.advanceTimersByTimeAsync(SHELL_REVALIDATE_INTERVAL_MS * 3);
      changeTabVisibility(true);
      changeTabVisibility(false);

      expect(shell.probe).not.toHaveBeenCalled();
    });

    it("does not probe on a client navigation", async () => {
      navigationProbe.refreshes = 0;
      await mountWith({}, NavigationProbe);

      for (const [callback] of navigation.afterNavigate.mock.calls) {
        callback();
        callback();
      }

      expect(navigationProbe.refreshes).toBeGreaterThan(0);
      expect(shell.probe).not.toHaveBeenCalled();
    });
  });

  it("reloads the auth store's session when a revalidation finds a different user", async () => {
    const loadSession = vi.spyOn(AuthStore.prototype, "loadSession").mockResolvedValue();
    const screen = await render(AuthenticatedLayoutHarness, {
      props: { data: layoutData() },
    });
    await expect.element(page.getByText("page content")).toBeVisible();
    // The store loads within whenIdle's cap, which is longer than waitFor's default.
    await vi.waitFor(() => expect(loadSession).toHaveBeenCalledTimes(1), {
      timeout: IDLE_TIMEOUT_MS + 1_000,
    });
    loadSession.mockClear();

    await screen.rerender({ data: layoutData() });
    expect(loadSession).not.toHaveBeenCalled();

    await screen.rerender({
      data: layoutData({
        user: { subjectId: "subject-2", name: "Other User", roles: [], permissions: [] },
      }),
    });

    await vi.waitFor(() => expect(loadSession).toHaveBeenCalledTimes(1));
  });

  it("tears realtime down when glucose read is withdrawn and restarts it when restored", async () => {
    const initialize = vi.spyOn(RealtimeStore.prototype, "initialize").mockResolvedValue();
    const stop = vi.spyOn(RealtimeStore.prototype, "stop").mockImplementation(() => {});
    const screen = await render(AuthenticatedLayoutHarness, {
      props: { data: layoutData({ tenantless: false, canViewRealtimeData: true }) },
    });
    await expect.element(page.getByText("page content")).toBeVisible();
    expect(initialize).toHaveBeenCalled();
    expect(stop).not.toHaveBeenCalled();

    await screen.rerender({ data: layoutData({ tenantless: false, canViewRealtimeData: false }) });

    await vi.waitFor(() => expect(stop).toHaveBeenCalledTimes(1));

    initialize.mockClear();
    await screen.rerender({ data: layoutData({ tenantless: false, canViewRealtimeData: true }) });
    await vi.waitFor(() => expect(initialize).toHaveBeenCalledTimes(1));

    await screen.rerender({ data: layoutData({ tenantless: false, canViewRealtimeData: false }) });
    await vi.waitFor(() => expect(stop).toHaveBeenCalledTimes(2));
  });
});
