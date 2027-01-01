import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { page as pageState } from "$app/state";
import { GLUCOSE_NEUTRAL_COLOR } from "@nocturne/charts/core";
import { createQueryResource, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { flushIdle, resetIdle } from "#lib/test-stubs/when-idle.js";
import { chartLineColorMode } from "#lib/stores/appearance-store.svelte.js";
import { illustrations } from "#lib/stores/illustrations.svelte.js";

vi.mock("#lib/utils/when-idle.js", () => import("#lib/test-stubs/when-idle.js"));

// The sidebar's own remote calls; none says anything about which nav entries it offers.
const getDnd = vi.hoisted(() => vi.fn());
const updateDnd = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/user-preferences.remote.js", () => ({
  updateLanguagePreference: () => Promise.resolve(),
}));
vi.mock("#lib/api/generated/tenantAlertSettings.generated.remote.js", () => ({
  get: () => getDnd(),
  update: (arg: unknown) => updateDnd(arg),
}));

const wrapped = vi.hoisted(() => ({ availability: { available: false } as unknown }));
vi.mock("#lib/api/generated/wrappeds.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getAvailability: () => remoteQuery(() => wrapped.availability) };
});

// Switching tenant is a document navigation, which would take the test runner with it.
const visited: { urls: string[] } = vi.hoisted(() => ({ urls: [] }));
vi.mock("#lib/utils/tenant-host.js", async (importOriginal) => {
  const actual = await importOriginal<typeof import("#lib/utils/tenant-host.js")>();
  return {
    ...actual,
    goToTenant: (slug: string, baseDomain: string) => {
      visited.urls.push(actual.tenantUrl(slug, baseDomain, "https:"));
    },
  };
});

import Harness from "./AppSidebarHarness.test.svelte";

const link = (name: string) => page.getByRole("link", { name, exact: true });
const group = (name: string) => page.getByRole("button", { name, exact: true });
const option = (name: string) => page.getByRole("option", { name, exact: true });

/** A signed-in member, as the layout passes one down. */
const MEMBER = { subjectId: "s1", name: "Sam", roles: [], permissions: [] };

const TENANTS = [
  { slug: "alpha", displayName: "Alpha" },
  { slug: "bravo", displayName: "Bravo" },
  { slug: "charlie", displayName: "Charlie" },
];

/** The sidebar as a member of every tenant above sees it, viewing one that is not the first. */
async function renderViewingBravo() {
  pageState.data = { effectivePermissions: ["*"] };
  await render(Harness, {
    user: MEMBER,
    currentSlug: "bravo",
    baseDomain: "example.com",
    tenantTargets: TENANTS,
  });
}

describe("AppSidebar", () => {
  beforeEach(async () => {
    // Below the sidebar's mobile breakpoint it renders as a closed sheet and offers nothing.
    await page.viewport(1280, 900);
    pageState.data = {};
    (pageState.url as URL).pathname = "/";
    visited.urls = [];
    wrapped.availability = { available: false };
    resetIdle();
    getDnd.mockReset();
    getDnd.mockImplementation(() => remoteQuery(() => ({ dndManualActive: false })));
    updateDnd.mockReset();
    updateDnd.mockResolvedValue({ dndManualActive: true });
  });

  it("offers a public share the dashboard and a way to sign in, and nothing the owner acts on", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"] };

    await render(Harness, {});

    await expect.element(link("Dashboard")).toBeVisible();
    await expect.element(link("Sign in")).toBeVisible();
    await expect.element(group("Reports")).not.toBeInTheDocument();
    await expect.element(link("Food")).not.toBeInTheDocument();
    await expect.element(group("My settings")).not.toBeInTheDocument();
  });

  it("marks Do not disturb as the open page only there", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    (pageState.url as URL).pathname = "/alerts";
    const view = await render(Harness, { user: MEMBER });
    const entry = () => link("Do not disturb").element().parentElement!;
    await expect.element(link("Do not disturb")).toBeVisible();
    await expect.element(entry()).not.toHaveClass("system-mark");
    await view.unmount();

    (pageState.url as URL).pathname = "/alerts/dnd";
    await render(Harness, { user: MEMBER });
    await expect.element(link("Do not disturb")).toBeVisible();
    await expect.element(entry()).toHaveClass("bg-sidebar-accent", "system-mark");
  });

  it("offers a public share its reports when the share grants them", async () => {
    pageState.data = { effectivePermissions: ["glucose.read", "reports.read"] };

    await render(Harness, {});

    await expect.element(group("Reports")).toBeVisible();
    await expect.element(link("Calendar")).toBeVisible();
    await expect.element(group("My settings")).not.toBeInTheDocument();
  });

  it("offers a public share of the last 24 hours no calendar", async () => {
    pageState.data = {
      effectivePermissions: ["glucose.read", "reports.read"],
      limitTo24Hours: true,
    };

    await render(Harness, {});

    await expect.element(group("Reports")).toBeVisible();
    await expect.element(link("Calendar")).not.toBeInTheDocument();
  });

  it("renders the active page's selection edge with the menu, and none with illustrations off", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    const view = await render(Harness, { user: MEMBER });

    await expect.element(link("Dashboard")).toBeVisible();
    const edge = link("Dashboard").element().querySelector(".watercolour-incidental");
    expect(edge).not.toBeNull();
    expect(edge!.querySelector("canvas")).not.toBeNull();
    view.unmount();

    illustrations.current = "off";
    try {
      await render(Harness, { user: MEMBER });
      await expect.element(link("Dashboard")).toBeVisible();
      await expect.poll(() => document.querySelector(".watercolour-incidental")).toBeNull();
    } finally {
      illustrations.current = "animated";
    }
  });

  it("offers a member the surfaces they own", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    await render(Harness, { user: MEMBER });

    await expect.element(group("My settings")).toBeVisible();
    await expect.element(link("Food")).toBeVisible();
    await expect.element(group("Reports")).toBeVisible();
  });

  it("names the tenant on screen by its name and slug, before the switcher opens", async () => {
    await renderViewingBravo();

    await expect.element(group("Bravo (bravo)")).toBeVisible();
  });

  it("holds the tenant on screen as the switcher's selection", async () => {
    await renderViewingBravo();

    await group("Bravo (bravo)").click();

    await expect.element(option("Bravo (bravo)")).toHaveAttribute("aria-selected", "true");
    await expect.element(option("Alpha (alpha)")).not.toHaveAttribute("aria-selected");
  });

  it("lists every tenant the moment the switcher opens", async () => {
    await renderViewingBravo();

    await group("Bravo (bravo)").click();

    await expect.element(option("Alpha (alpha)")).toBeVisible();
    await expect.element(option("Charlie (charlie)")).toBeVisible();
  });

  it("goes to the host of the tenant the visitor picks", async () => {
    await renderViewingBravo();

    await group("Bravo (bravo)").click();
    await option("Charlie (charlie)").click();
    expect(visited.urls).toEqual(["https://charlie.example.com/"]);
  });

  it("offers the member's own data on the apex host, where no tenant is on screen", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    await render(Harness, { user: MEMBER, baseDomain: "example.com", tenantTargets: TENANTS });

    await group("My data").click();

    await expect.element(option("My data")).toHaveAttribute("aria-selected", "true");
    await expect.element(option("Alpha (alpha)")).toBeVisible();
  });

  it("shows a multi-tenant member the switcher and the Tenants item", async () => {
    await renderViewingBravo();

    await expect.element(page.getByText("Viewing data for")).toBeVisible();
    await expect.element(link("People")).toBeVisible();
  });

  it("offers a single-tenant member no switcher and no Tenants item", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    await render(Harness, {
      user: MEMBER,
      currentSlug: "alpha",
      baseDomain: "example.com",
      tenantTargets: TENANTS.slice(0, 1),
    });

    await expect.element(link("Dashboard")).toBeVisible();
    await expect.element(page.getByText("Viewing data for")).not.toBeInTheDocument();
    await expect.element(link("People")).not.toBeInTheDocument();
  });

  it("offers Wrapped, marked new, just above Goals while the year in review is open", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    wrapped.availability = { available: true, year: 2026 };

    await render(Harness, { user: MEMBER });
    await expect.element(link("Goals")).toBeVisible();
    await expect.element(page.getByRole("link", { name: "Wrapped New" })).not.toBeInTheDocument();
    flushIdle();

    const entry = page.getByRole("link", { name: "Wrapped New" });
    await expect.element(entry).toHaveAttribute("href", "/wrapped");
    await expect.element(entry.getByText("New", { exact: true })).toBeVisible();
    const items = [...document.querySelectorAll("[data-sidebar=menu-item]")];
    const at = (name: string) =>
      items.findIndex((item) => item.contains(page.getByRole("link", { name }).element()));
    expect(at("Wrapped New")).toBe(at("Goals") - 1);
  });

  it("offers no Wrapped while the year in review is closed", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    await render(Harness, { user: MEMBER });
    flushIdle();

    await expect.element(link("Goals")).toBeVisible();
    await expect.element(page.getByRole("link", { name: "Wrapped New" })).not.toBeInTheDocument();
  });

  it("renders a group's items once it is opened, and keeps them when it closes", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    await render(Harness, { user: MEMBER });
    await expect.element(group("Reports")).toBeVisible();
    const items = () => document.querySelectorAll('[data-slot="sidebar-menu-sub-item"]').length;
    expect(items()).toBe(0);

    await group("Reports").click();
    await expect.poll(items).toBeGreaterThan(0);
    const opened = items();

    await group("Reports").click();
    expect(items()).toBe(opened);
  });

  it("reads the Do not disturb state the first time the alerts group opens", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    await render(Harness, { user: MEMBER });
    flushIdle();

    await expect.element(group("Alerts")).toBeVisible();
    await Promise.resolve();
    expect(getDnd).not.toHaveBeenCalled();

    await group("Alerts").click();

    await expect.element(page.getByRole("switch", { name: "Toggle Do not disturb" })).toBeVisible();
    await vi.waitFor(() => expect(getDnd).toHaveBeenCalledOnce());

    await group("Alerts").click();
    await group("Alerts").click();

    expect(getDnd).toHaveBeenCalledOnce();
  });

  it("never offers the switcher to a guest or a signed-out viewer", async () => {
    pageState.data = { effectivePermissions: ["*"] };

    await render(Harness, {
      user: MEMBER,
      isGuestSession: true,
      baseDomain: "example.com",
      tenantTargets: TENANTS,
    });
    await render(Harness, { baseDomain: "example.com" });

    await expect.element(link("Dashboard").first()).toBeVisible();
    await expect.element(page.getByText("Viewing data for")).not.toBeInTheDocument();
  });

  it("reads the Do not disturb state straight away on an alerts page", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    (pageState.url as URL).pathname = "/alerts/dnd";

    await render(Harness, { user: MEMBER });

    await expect.element(page.getByRole("switch", { name: "Toggle Do not disturb" })).toBeVisible();
    await vi.waitFor(() => expect(getDnd).toHaveBeenCalledOnce());
  });

  it("holds the Do not disturb switch until the settings it saves back have been read", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    let resolveRead: (settings: unknown) => void = () => {};
    getDnd.mockImplementation(() =>
      createQueryResource(() => new Promise((resolve) => (resolveRead = resolve)))
    );

    await render(Harness, { user: MEMBER });
    flushIdle();
    await group("Alerts").click();

    const toggle = page.getByRole("switch", { name: "Toggle Do not disturb" });
    await expect.element(toggle).toBeDisabled();
    await vi.waitFor(() => expect(getDnd).toHaveBeenCalledOnce());

    (toggle.element() as HTMLElement).click();
    expect(updateDnd).not.toHaveBeenCalled();

    resolveRead({ dndManualActive: false, dndScheduleEnabled: true });

    await expect.element(toggle).toBeEnabled();
    await toggle.click();

    await vi.waitFor(() =>
      expect(updateDnd).toHaveBeenCalledWith(
        expect.objectContaining({ dndManualActive: true, dndScheduleEnabled: true })
      )
    );
  });

  it("draws the glucose sparkline in one neutral colour, with no therapy state in the store", async () => {
    chartLineColorMode.current = "threshold";
    try {
      const { container } = await render(Harness, {});

      await vi.waitFor(() =>
        expect(container.querySelector(`path[stroke="${GLUCOSE_NEUTRAL_COLOR}"]`)).not.toBeNull()
      );
      expect(container.querySelectorAll("linearGradient")).toHaveLength(0);
    } finally {
      chartLineColorMode.current = "continuous";
    }
  });

  describe("Do not disturb indicator", () => {
    const dndLink = () => page.getByRole("link", { name: "Do not disturb" });
    const showsBellOff = () =>
      document.querySelector('a[href$="/alerts/dnd"] svg.lucide-bell-off') !== null;

    async function renderWith(settings: unknown) {
      pageState.data = { effectivePermissions: ["*"] };
      (pageState.url as URL).pathname = "/alerts/dnd";
      getDnd.mockImplementation(() => remoteQuery(() => settings));
      await render(Harness, { user: MEMBER });
      await vi.waitFor(() => expect(getDnd).toHaveBeenCalledOnce());
    }

    it("marks a schedule that is in effect", async () => {
      await renderWith({
        dndManualActive: false,
        dndScheduleEnabled: true,
        dndScheduleActiveNow: true,
      });

      await expect
        .element(dndLink())
        .toHaveAttribute("title", "Scheduled Do not disturb window is on now");
      await vi.waitFor(() => expect(showsBellOff()).toBe(true));
    });

    it("says only that a schedule is configured while it is not in effect", async () => {
      await renderWith({
        dndManualActive: false,
        dndScheduleEnabled: true,
        dndScheduleActiveNow: false,
      });

      await expect
        .element(dndLink())
        .toHaveAttribute("title", "Scheduled Do not disturb window configured");
      expect(showsBellOff()).toBe(false);
    });

    it("shows nothing when there is neither a schedule nor a mute", async () => {
      await renderWith({
        dndManualActive: false,
        dndScheduleEnabled: false,
        dndScheduleActiveNow: false,
      });

      await expect
        .element(page.getByRole("switch", { name: "Toggle Do not disturb" }))
        .toBeEnabled();
      await expect.element(dndLink()).not.toHaveAttribute("title");
      expect(showsBellOff()).toBe(false);
    });

    it("reads the settings again when the tab becomes visible", async () => {
      await renderWith({
        dndManualActive: false,
        dndScheduleEnabled: true,
        dndScheduleActiveNow: false,
      });
      await expect
        .element(dndLink())
        .toHaveAttribute("title", "Scheduled Do not disturb window configured");

      getDnd.mockImplementation(() =>
        remoteQuery(() => ({
          dndManualActive: false,
          dndScheduleEnabled: true,
          dndScheduleActiveNow: true,
        }))
      );
      document.dispatchEvent(new Event("visibilitychange"));

      await vi.waitFor(() => expect(getDnd).toHaveBeenCalledTimes(2));
      await expect
        .element(dndLink())
        .toHaveAttribute("title", "Scheduled Do not disturb window is on now");
    });
  });
});

describe("the collapsed sidebar", () => {
  it("names each entry that shows only its icon", async () => {
    pageState.data = { effectivePermissions: ["*"] };
    await render(Harness, { user: MEMBER, open: false });

    await expect.element(group("Reports")).toBeVisible();
    await expect.element(link("Dashboard")).toBeVisible();
  });
});
