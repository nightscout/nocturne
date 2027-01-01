import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect, vi, beforeEach } from "vitest";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

// Mock the generated remote functions before importing the component.
// The component calls getDevices()/getCapabilityCatalog() as reactive queries
// (reading `.current`) and rename()/revoke() as command functions.
const rename = vi.fn().mockResolvedValue({});
const revoke = vi.fn().mockResolvedValue({ success: true });

let devicesCurrent: unknown[] = [];
let unread: unknown;
const catalogCurrent = {
  kinds: ["companion", "prelude", "tv"],
  alertScreenKinds: ["tv"],
  capabilities: [
    {
      key: "notify",
      label: "Notifications",
      requiredScope: "device.notify",
      kinds: ["companion"],
      isHardware: false,
    },
    {
      key: "torch",
      label: "Flashlight",
      requiredScope: "device.actuate",
      kinds: ["companion"],
      isHardware: true,
    },
  ],
};

vi.mock("#lib/api/generated/clientDevices.generated.remote.js", () => ({
  getDevices: () => unread ?? remoteQuery(() => devicesCurrent),
  getCapabilityCatalog: () => remoteQuery(() => catalogCurrent),
  rename: (...args: unknown[]) => rename(...args),
  revoke: (...args: unknown[]) => revoke(...args),
}));

import ClientDevices from "./ClientDevices.svelte";

function makeDevice(overrides: Record<string, unknown> = {}) {
  return {
    id: "dev-1",
    installId: "install-1",
    kind: "companion",
    label: "My Laptop",
    linkedToApp: false,
    capabilities: ["notify", "torch"],
    lastSeenAt: new Date(Date.now() - 5 * 60_000).toISOString(),
    createdAt: new Date().toISOString(),
    ...overrides,
  };
}

describe("ClientDevices", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    devicesCurrent = [];
  });

  it("shows an empty state when there are no devices", async () => {
    devicesCurrent = [];
    await render(ClientDevices);

    await expect.element(page.getByText("No registered devices")).toBeVisible();
  });

  it("lists a device with its kind label and capabilities", async () => {
    devicesCurrent = [makeDevice()];
    await render(ClientDevices);

    await expect.element(page.getByText("My Laptop")).toBeVisible();
    // Kind badge maps "companion" -> "Companion" (exact avoids the intro copy
    // "...such as the desktop Companion").
    await expect.element(page.getByText("Companion", { exact: true })).toBeVisible();
    // Capabilities use the catalog human labels
    await expect.element(page.getByText("Notifications")).toBeVisible();
    await expect.element(page.getByText("Flashlight")).toBeVisible();
  });

  it("names the app a device is paired through", async () => {
    devicesCurrent = [makeDevice({ appName: "Prelude", linkedToApp: true })];
    await render(ClientDevices);

    await expect.element(page.getByText("Paired through Prelude")).toBeVisible();
    await expect
      .element(page.getByText("Not linked to an app", { exact: false }))
      .not.toBeInTheDocument();
  });

  it("says a linked device whose app reports no name is still paired with an app", async () => {
    devicesCurrent = [makeDevice({ appName: null, linkedToApp: true })];
    await render(ClientDevices);

    await expect
      .element(page.getByText("Paired through an app that reports no name."))
      .toBeVisible();
    await expect
      .element(page.getByText("Not linked to an app", { exact: false }))
      .not.toBeInTheDocument();
  });

  it("says an unlinked device will not be removed by revoking an app", async () => {
    devicesCurrent = [makeDevice()];
    await render(ClientDevices);

    await expect
      .element(page.getByText("Not linked to an app. Revoking an app will not remove this device."))
      .toBeVisible();
    await expect
      .element(page.getByText("Paired through", { exact: false }))
      .not.toBeInTheDocument();
  });

  it("title-cases an unknown device kind in the badge", async () => {
    devicesCurrent = [makeDevice({ kind: "widget", label: undefined, capabilities: [] })];
    await render(ClientDevices);

    // Shared deviceKindLabel falls back to the title-cased kind; it appears as
    // both the display name (no label) and the kind badge.
    await expect.element(page.getByText("Widget", { exact: true }).first()).toBeVisible();
  });

  it("renames a device via inline edit -> rename command", async () => {
    devicesCurrent = [makeDevice()];
    await render(ClientDevices);

    await page.getByRole("button", { name: "Rename" }).click();

    const input = page.getByRole("textbox", { name: "Device name" });
    await input.fill("Work Desktop");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => {
      expect(rename).toHaveBeenCalledWith({
        id: "dev-1",
        request: { label: "Work Desktop" },
      });
    });
  });

  it.each([
    { kind: "companion", until: "It stops receiving alerts until it connects again." },
    { kind: "tv", until: "It stops showing alerts until you pair it again." },
  ])("says when a revoked $kind gets alerts again", async ({ kind, until }) => {
    devicesCurrent = [makeDevice({ kind })];
    await render(ClientDevices);

    await page.getByRole("button", { name: "Revoke" }).first().click();

    await expect.element(page.getByText(until, { exact: false })).toBeVisible();
  });

  it("revokes a device after confirming the dialog", async () => {
    devicesCurrent = [makeDevice()];
    await render(ClientDevices);

    await page.getByRole("button", { name: "Revoke" }).first().click();

    // Confirm dialog action (second "Revoke" button — the dialog action)
    await page.getByRole("button", { name: "Revoke" }).last().click();

    await vi.waitFor(() => {
      expect(revoke).toHaveBeenCalledWith("dev-1");
    });
  });
});

describe("a list that is not read", () => {
  afterEach(() => {
    unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    unread = pendingQuery();
    await render(ClientDevices);

    await expect.element(page.getByRole("status", { name: "Loading" }).first()).toBeVisible();
    expect(page.getByText(/No registered devices/).elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    unread = remoteQueryError(new Error("no answer"));
    await render(ClientDevices);

    await expect
      .element(page.getByText("Could not load the devices. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText(/No registered devices/).elements()).toHaveLength(0);
  });
});
