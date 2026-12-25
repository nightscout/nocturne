import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, it, expect, beforeEach, vi } from "vitest";
import { pendingQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

interface StubDevice {
  id: string;
  deviceDescription: string;
  isCurrent: boolean;
  createdAt: string;
  expiresAt: string;
}

let devices: StubDevice[] = [];
let unread: unknown;
let revokeImpl: (id: string) => Promise<unknown>;
const revokeAll = vi.fn(() => Promise.resolve({}));

vi.mock("#lib/api/generated/trustedDevices.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    list: () => unread ?? remoteQuery(() => devices, { refresh: () => Promise.resolve() }),
    revoke: remoteCommand((id) => revokeImpl(id as string)),
    revokeAll: remoteCommand(() => revokeAll()),
  };
});

import TrustedDevices from "./TrustedDevices.svelte";

const laptop: StubDevice = {
  id: "device-1",
  deviceDescription: "Firefox on Linux",
  isCurrent: true,
  createdAt: "2026-11-01T00:00:00Z",
  expiresAt: "2026-12-01T00:00:00Z",
};
const phone: StubDevice = {
  id: "device-2",
  deviceDescription: "Safari on iPhone",
  isCurrent: false,
  createdAt: "2026-11-05T00:00:00Z",
  expiresAt: "2026-12-05T00:00:00Z",
};

describe("TrustedDevices", () => {
  beforeEach(() => {
    devices = [laptop];
    revokeImpl = () => Promise.resolve({});
    revokeAll.mockClear();
  });

  it("says how a device becomes trusted when none is", async () => {
    devices = [];

    await render(TrustedDevices);

    await expect.element(page.getByText("No trusted devices")).toBeVisible();
    await expect.element(page.getByText(/select “Trust this device”/)).toBeVisible();
  });

  it("marks the device the page is open on", async () => {
    devices = [laptop, phone];

    await render(TrustedDevices);

    await expect.element(page.getByText("Firefox on Linux")).toBeVisible();
    await expect.element(page.getByText("Safari on iPhone")).toBeVisible();
    await expect.element(page.getByText("This device")).toBeVisible();
  });

  it("removes the device the person confirmed", async () => {
    const revoked: string[] = [];
    revokeImpl = (id) => {
      revoked.push(id);
      return Promise.resolve({});
    };

    await render(TrustedDevices);
    await page.getByRole("button", { name: "Remove", exact: true }).click();
    await page.getByRole("button", { name: "Remove", exact: true }).last().click();

    const banner = page.getByRole("status");
    await expect.element(banner).toMatchTextContent("Device removed.");
    expect(banner.element().querySelector("canvas")).toBeNull();
    expect(revoked).toEqual(["device-1"]);
  });

  it("says the removal failed when the device is already gone", async () => {
    // A rejected generated remote function is SvelteKit's `HttpError`: `{ status, body }`. The
    // API answers 404 for a device the account no longer holds.
    revokeImpl = () => Promise.reject({ status: 404, body: { message: "Not Found" } });

    await render(TrustedDevices);
    await page.getByRole("button", { name: "Remove", exact: true }).click();
    await page.getByRole("button", { name: "Remove", exact: true }).last().click();

    await expect.element(page.getByText("Could not remove the device. Try again.")).toBeVisible();
    await expect.element(page.getByText("Device removed.")).not.toBeInTheDocument();
  });

  it("offers to remove all only when there is more than one device", async () => {
    await render(TrustedDevices);
    await expect.element(page.getByRole("button", { name: "Remove all" })).not.toBeInTheDocument();
  });

  it("removes every device after confirmation", async () => {
    devices = [laptop, phone];

    await render(TrustedDevices);
    await page.getByRole("button", { name: "Remove all" }).click();
    await page.getByRole("button", { name: "Remove all" }).last().click();

    const banner = page.getByRole("status");
    await expect.element(banner).toMatchTextContent("All trusted devices removed.");
    expect(banner.element().querySelector("canvas")).toBeNull();
    expect(revokeAll).toHaveBeenCalledOnce();
  });
});

describe("a list that is not read", () => {
  afterEach(() => {
    unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    unread = pendingQuery();
    await render(TrustedDevices);

    await expect.element(page.getByRole("status", { name: "Loading" }).first()).toBeVisible();
    expect(page.getByText("No trusted devices").elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    unread = remoteQueryError(new Error("no answer"));
    await render(TrustedDevices);

    await expect
      .element(page.getByText("Could not load the trusted devices. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText("No trusted devices").elements()).toHaveLength(0);
  });
});
