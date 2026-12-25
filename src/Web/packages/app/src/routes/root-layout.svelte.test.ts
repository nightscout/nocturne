import { render } from "vitest-browser-svelte";
import type { ComponentProps } from "svelte";
import { page, userEvent } from "vitest/browser";
import { flushSync } from "svelte";
import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";
import * as appState from "$app/state";

const beacon = vi.hoisted(() => ({ arrived: vi.fn((_routeId: string | null | undefined) => {}) }));
const navigation = vi.hoisted(() => ({
  callbacks: [] as Array<(nav: { to: { route: { id: string | null } } | null }) => void>,
}));

const chunk = vi.hoisted(() => ({ broken: false }));

vi.mock("#lib/utils/lazy-component.svelte.js", async (importOriginal) => {
  const actual = await importOriginal<typeof import("#lib/utils/lazy-component.svelte.js")>();
  return {
    ...actual,
    lazyComponent: ((loader, options) =>
      actual.lazyComponent(() => {
        return chunk.broken ? Promise.reject(new Error("chunk failed")) : loader();
      }, options)) as typeof actual.lazyComponent,
  };
});

vi.mock("#lib/telemetry/page-view-beacon.js", () => ({ createPageViewBeacon: () => beacon }));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  afterNavigate: (callback: (typeof navigation.callbacks)[number]) =>
    navigation.callbacks.push(callback),
  invalidate: async () => {},
}));

import RootLayoutHarness from "./RootLayoutHarness.test.svelte";
import Layout from "./+layout.svelte";
import { lateSignIn } from "#lib/components/auth/late-sign-in.svelte.js";
import { confirmIdentity } from "#lib/components/auth/confirm-identity.svelte.js";

type LayoutData = ComponentProps<typeof Layout>["data"];

const PUBLIC_ROUTE = "/(wrapped-public)/wrapped-link/[token=wrappedToken]";
const APP_ROUTE = "/(authenticated)/reports/agp";

function layoutData(isWrappedHost: boolean): LayoutData {
  return { displayPreferences: [], displayLanguage: "en", isWrappedHost } as unknown as LayoutData;
}

function navigateTo(routeId: string) {
  for (const callback of navigation.callbacks) callback({ to: { route: { id: routeId } } });
}

describe("the root layout's page views", () => {
  beforeEach(() => {
    beacon.arrived.mockClear();
    navigation.callbacks.length = 0;
  });

  it("reports no view of a page on the wrapped host, on mount or on a navigation", async () => {
    appState.page.route.id = PUBLIC_ROUTE;

    await render(RootLayoutHarness, { data: layoutData(true) });
    await expect.element(page.getByText("page content")).toBeVisible();
    navigateTo(PUBLIC_ROUTE);

    expect(beacon.arrived).not.toHaveBeenCalled();
  });

  it("reports the page by route id on any other host", async () => {
    appState.page.route.id = APP_ROUTE;

    await render(RootLayoutHarness, { data: layoutData(false) });
    await expect.element(page.getByText("page content")).toBeVisible();
    navigateTo(APP_ROUTE);

    expect(beacon.arrived).toHaveBeenCalledWith(APP_ROUTE);
  });
});

describe("the root layout's late sign-in dialog", () => {
  afterEach(() => {
    while (lateSignIn.recoveryCodes.length > 0) lateSignIn.dismiss();
    lateSignIn.dismissRecoveryEnrolment();
  });

  it("shows first recovery codes that landed after the sign-in form closed", async () => {
    appState.page.route.id = APP_ROUTE;
    await render(RootLayoutHarness, { data: layoutData(false) });
    await expect.element(page.getByText("page content")).toBeVisible();

    await lateSignIn.land(["AAAAA-BBBBB"]);

    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
  });

  it("offers the enrolment link of a recovery session that landed after the form closed", async () => {
    appState.page.route.id = APP_ROUTE;
    await render(RootLayoutHarness, { data: layoutData(false) });
    await expect.element(page.getByText("page content")).toBeVisible();

    lateSignIn.holdRecoveryEnrolment("/auth/recovery/passkey?username=alex");

    await expect
      .element(page.getByRole("link", { name: "Create a passkey" }))
      .toHaveAttribute("href", "/auth/recovery/passkey?username=alex");
  });

  /** Clicks the dialog's overlay in a corner the dialog does not cover. */
  async function clickOutside() {
    await userEvent.click(document.querySelector('[data-slot="dialog-overlay"]')!, {
      position: { x: 5, y: 5 },
    });
  }

  it.each([
    ["Escape", () => userEvent.keyboard("{Escape}")],
    ["a click outside", clickOutside],
  ])(
    "lets %s dismiss the enrolment link, since the person may choose not to follow it",
    async (_way, close) => {
      await render(RootLayoutHarness, { data: layoutData(false) });
      lateSignIn.holdRecoveryEnrolment("/auth/recovery/passkey?username=alex");
      await expect.element(page.getByRole("link", { name: "Create a passkey" })).toBeVisible();

      await close();

      await expect
        .element(page.getByRole("link", { name: "Create a passkey" }))
        .not.toBeInTheDocument();
      expect(lateSignIn.recoveryEnrolment).toBeNull();
    }
  );

  it("keeps the codes on screen through a click outside", async () => {
    await render(RootLayoutHarness, { data: layoutData(false) });
    await lateSignIn.land(["AAAAA-BBBBB"]);
    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();

    await clickOutside();

    await expect.element(page.getByText("AAAAA-BBBBB")).toBeVisible();
    expect(lateSignIn.recoveryCodes).toEqual(["AAAAA-BBBBB"]);
  });
});

describe("the root layout's late sign-in dialog, which must not wait on a chunk", () => {
  afterEach(() => {
    lateSignIn.dismissRecoveryEnrolment();
  });

  it("renders the moment something waits, with no import in between", async () => {
    await render(RootLayoutHarness, { data: layoutData(false) });
    await expect.element(page.getByText("page content")).toBeVisible();

    lateSignIn.holdRecoveryEnrolment("/auth/recovery/passkey?username=alex");
    flushSync();

    expect(document.querySelector('a[href="/auth/recovery/passkey?username=alex"]')).not.toBeNull();
  });
});

describe("the root layout's confirm prompt when its chunk will not load", () => {
  beforeEach(() => {
    vi.spyOn(console, "error").mockImplementation(() => {});
  });

  afterEach(() => {
    chunk.broken = false;
    vi.useRealTimers();
    vi.restoreAllMocks();
    confirmIdentity.settle(false);
  });

  it("answers the caller as not signed in once the retries run out, and opens the dialog on the next request", async () => {
    await render(RootLayoutHarness, { data: layoutData(false) });
    await expect.element(page.getByText("page content")).toBeVisible();
    chunk.broken = true;
    vi.useFakeTimers();

    const first = confirmIdentity.request();
    await vi.advanceTimersByTimeAsync(1000 + 2000 + 4000);
    flushSync();

    await expect(first).resolves.toBe(false);
    expect(confirmIdentity.open).toBe(false);

    chunk.broken = false;
    vi.useRealTimers();
    const second = confirmIdentity.request();
    await expect.element(page.getByText("Confirm it is you")).toBeVisible();
    confirmIdentity.settle(false);
    await expect(second).resolves.toBe(false);
  });
});
