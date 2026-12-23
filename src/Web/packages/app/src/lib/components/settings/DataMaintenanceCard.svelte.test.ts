import { render } from "vitest-browser-svelte";
import { page as browser } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { tick } from "svelte";
import { page } from "$app/state";

// The dialogs each open a remote command on mount; the card under test only owns whether they
// are reachable, so they are stubbed down to nothing renderable.
vi.mock("#lib/components/connectors/DeduplicationDialog.svelte", () => ({
  default: () => {},
}));
vi.mock("#lib/components/connectors/DemoDataSection.svelte", () => ({
  default: () => {},
}));

type Presence = { value: { hasDemoData: boolean } | undefined };
const presence = vi.hoisted(() => ({ held: undefined as unknown as Presence }));
vi.mock("#lib/api/generated/services.generated.remote.js", async () => {
  const { reactiveFields } = await import("#lib/test-stubs/reactive-fields.svelte.js");
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  presence.held = reactiveFields<Presence>({ value: undefined });
  return { getDemoDataPresence: () => remoteQuery(() => presence.held.value) };
});

type CurrentRun = { value: { run: { state: string } | null } | undefined };
const deduplication = vi.hoisted(() => ({
  held: undefined as unknown as CurrentRun,
  requested: vi.fn(),
}));
vi.mock("#lib/api/generated/deduplications.generated.remote.js", async () => {
  const { reactiveFields } = await import("#lib/test-stubs/reactive-fields.svelte.js");
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  deduplication.held = reactiveFields<CurrentRun>({ value: undefined });
  return {
    getCurrentJobStatus: () => {
      deduplication.requested();
      return remoteQuery(() => deduplication.held.value);
    },
  };
});

import DataMaintenanceCard from "./DataMaintenanceCard.svelte";

describe("DataMaintenanceCard", () => {
  beforeEach(() => {
    page.data = { effectivePermissions: [], isPlatformAdmin: false };
    presence.held.value = { hasDemoData: true };
    deduplication.held.value = { run: null };
    deduplication.requested.mockClear();
  });

  it("says why deduplication is unavailable to a history-limited owner, and sends no status query", async () => {
    page.data = {
      effectivePermissions: ["*"],
      isPlatformAdmin: false,
      limitTo24Hours: true,
    };
    await render(DataMaintenanceCard);

    await expect.element(browser.getByTestId("deduplicate-records")).toBeVisible();
    await expect
      .element(browser.getByTestId("deduplication-unavailable"))
      .toMatchTextContent(
        "Deduplication is not available. It reads all of your history, and this access is limited to the last 24 hours."
      );
    expect(document.body.textContent).not.toContain("Run deduplication");
    expect(document.body.textContent).not.toContain("Deduplication running...");
    expect(deduplication.requested).not.toHaveBeenCalled();
  });

  it("sends the status query and offers the run to an owner with full history", async () => {
    page.data = {
      effectivePermissions: ["*"],
      isPlatformAdmin: false,
      limitTo24Hours: false,
    };
    await render(DataMaintenanceCard);

    await expect.element(browser.getByText("Run deduplication")).toBeVisible();
    expect(deduplication.requested).toHaveBeenCalled();
    expect(document.querySelector('[data-testid="deduplication-unavailable"]')).toBeNull();
  });

  it.each(["Pending", "Running"])(
    "says deduplication is running while the tenant's current run is %s, before the dialog is opened",
    async (state) => {
      page.data = { effectivePermissions: ["*"], isPlatformAdmin: false };
      deduplication.held.value = { run: { state } };
      await render(DataMaintenanceCard);

      await expect.element(browser.getByText("Deduplication running...")).toBeVisible();
      expect(document.body.textContent).not.toContain("Run deduplication");
    }
  );

  it.each([null, { state: "Completed" }, { state: "Failed" }, { state: "Cancelled" }])(
    "offers to run deduplication when the tenant's current run is %j",
    async (run) => {
      page.data = { effectivePermissions: ["*"], isPlatformAdmin: false };
      deduplication.held.value = { run };
      await render(DataMaintenanceCard);

      await expect.element(browser.getByText("Run deduplication")).toBeVisible();
      expect(document.body.textContent).not.toContain("Deduplication running...");
    }
  );

  it("offers nothing to someone the API would refuse", async () => {
    // Both tools are RequireSuperuser server-side. An ordinary member opens Data Quality to set a
    // sleep schedule, so a Remove Demo Data button that could only 403 is worse than none.
    page.data = {
      effectivePermissions: ["glucose.read"],
      isPlatformAdmin: false,
    };
    await render(DataMaintenanceCard);

    expect(document.querySelector('[data-testid="deduplicate-records"]')).toBeNull();
    expect(document.body.textContent).not.toContain("Delete demo data");
  });

  it("offers both tools to an owner holding the wildcard scope", async () => {
    page.data = { effectivePermissions: ["*"], isPlatformAdmin: false };
    await render(DataMaintenanceCard);

    await expect.element(browser.getByTestId("deduplicate-records")).toBeVisible();
    expect(document.body.textContent).toContain("Delete demo data");
  });

  it("offers only demo data deletion to a member holding tenant.settings", async () => {
    // Deduplication is RequireSuperuser; deleting demo data is tenant.settings. A tenant
    // administrator holds the second and not the first.
    page.data = {
      effectivePermissions: ["tenant.settings"],
      isPlatformAdmin: false,
    };
    await render(DataMaintenanceCard);

    expect(document.querySelector('[data-testid="deduplicate-records"]')).toBeNull();
    expect(document.body.textContent).toContain("Delete demo data");
  });

  it("offers no demo data deletion when the tenant holds no demo data", async () => {
    presence.held.value = { hasDemoData: false };
    page.data = { effectivePermissions: ["*"], isPlatformAdmin: false };
    await render(DataMaintenanceCard);

    await expect.element(browser.getByTestId("deduplicate-records")).toBeVisible();
    expect(document.body.textContent).not.toContain("Delete demo data");
  });

  it("shows no card to a tenant administrator when there is no demo data", async () => {
    presence.held.value = undefined;
    page.data = {
      effectivePermissions: ["tenant.settings"],
      isPlatformAdmin: false,
    };
    await render(DataMaintenanceCard);

    presence.held.value = { hasDemoData: false };
    await tick();
    expect(document.body.textContent).not.toContain("Data maintenance");

    // The card follows the answer, so the absence above is the settled state, not a first frame.
    presence.held.value = { hasDemoData: true };
    await expect.element(browser.getByText("Data maintenance")).toBeVisible();
  });
});
