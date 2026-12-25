import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";

let current: {
  available: boolean;
  email?: string | null;
  confirmed?: boolean;
  accountPortalUrl?: string | null;
};
const setRecoveryEmail = vi.fn();
const deleteRecoveryEmail = vi.fn();
const send = vi.fn();

vi.mock("#lib/api/generated/recoveryEmails.generated.remote.js", () => ({
  getRecoveryEmail: () => remoteQuery(() => current),
  setRecoveryEmail: (arg: unknown) => setRecoveryEmail(arg),
  deleteRecoveryEmail: () => deleteRecoveryEmail(),
}));
vi.mock("#lib/api/generated/emailConfirmations.generated.remote.js", () => ({
  send: () => send(),
}));

import RecoveryEmailSection from "./RecoveryEmailSection.svelte";

describe("RecoveryEmailSection", () => {
  beforeEach(() => {
    setRecoveryEmail
      .mockReset()
      .mockResolvedValue({ email: "a@example.test", confirmed: false, sent: true });
    deleteRecoveryEmail.mockReset().mockResolvedValue({ success: true });
    send.mockReset().mockResolvedValue({ success: true });
  });

  it("is hidden where the site cannot send the confirming email", async () => {
    current = { available: true, email: null };
    const shown = await render(RecoveryEmailSection);
    await expect
      .element(page.getByText("Use an address that only you can read.", { exact: false }))
      .toBeVisible();
    shown.unmount();

    current = { available: false };
    const { container } = await render(RecoveryEmailSection);
    await Promise.resolve();

    expect(container.textContent?.trim()).toBe("");
  });

  it("asks for an address when there is none", async () => {
    current = { available: true, email: null, confirmed: false };
    await render(RecoveryEmailSection);

    await page.getByLabelText("Recovery email").fill("a@example.test");
    await page.getByRole("button", { name: "Save and send confirmation" }).click();

    expect(setRecoveryEmail).toHaveBeenCalledWith({ email: "a@example.test" });
  });

  it("shows an unconfirmed address with resend, change and remove", async () => {
    current = { available: true, email: "a@example.test", confirmed: false };
    await render(RecoveryEmailSection);

    await expect.element(page.getByText("a@example.test")).toBeVisible();
    await expect.element(page.getByText("Not confirmed yet")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Change" })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Remove" })).toBeVisible();

    await page.getByRole("button", { name: "Resend" }).click();
    expect(send).toHaveBeenCalledTimes(1);
  });

  it("shows a confirmed address without a resend", async () => {
    current = { available: true, email: "a@example.test", confirmed: true };
    await render(RecoveryEmailSection);

    await expect.element(page.getByText("Confirmed", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Change" })).toBeVisible();
    expect(page.getByRole("button", { name: "Resend" }).elements()).toHaveLength(0);
  });

  it("tells an owner the address is also the subscription's and links to it", async () => {
    current = {
      available: true,
      email: "a@example.test",
      confirmed: true,
      accountPortalUrl: "https://example.test/account",
    };
    await render(RecoveryEmailSection);

    await expect
      .element(page.getByText(/use each address that you confirm here for your\s+subscription/))
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Manage your subscription" }))
      .toHaveAttribute("href", "https://example.test/account");
  });

  it("says nothing about a subscription while there is no address or the form is open", async () => {
    current = {
      available: true,
      email: null,
      confirmed: false,
      accountPortalUrl: "https://example.test/account",
    };
    const empty = await render(RecoveryEmailSection);
    await expect.element(page.getByLabelText("Recovery email")).toBeVisible();
    expect(page.getByText(/subscription/).elements()).toHaveLength(0);
    empty.unmount();

    current = {
      available: true,
      email: "a@example.test",
      confirmed: true,
      accountPortalUrl: "https://example.test/account",
    };
    await render(RecoveryEmailSection);
    await page.getByRole("button", { name: "Change" }).click();
    await expect.element(page.getByLabelText("Recovery email")).toBeVisible();
    expect(page.getByText(/subscription/).elements()).toHaveLength(0);
  });

  it("says nothing about a subscription when there is no account page for this caller", async () => {
    current = { available: true, email: "a@example.test", confirmed: true, accountPortalUrl: null };
    await render(RecoveryEmailSection);

    await expect.element(page.getByText("a@example.test")).toBeVisible();
    expect(page.getByText(/subscription/).elements()).toHaveLength(0);
  });

  it("removes the address", async () => {
    current = { available: true, email: "a@example.test", confirmed: true };
    await render(RecoveryEmailSection);

    await page.getByRole("button", { name: "Remove" }).click();

    expect(deleteRecoveryEmail).toHaveBeenCalledTimes(1);
  });

  it("changes the address through the same write", async () => {
    current = { available: true, email: "a@example.test", confirmed: true };
    await render(RecoveryEmailSection);

    await page.getByRole("button", { name: "Change" }).click();
    await page.getByLabelText("Recovery email").fill("b@example.test");
    await page.getByRole("button", { name: "Save and send confirmation" }).click();

    expect(setRecoveryEmail).toHaveBeenCalledWith({ email: "b@example.test" });
  });

  async function saveAddress() {
    await render(RecoveryEmailSection);
    await page.getByLabelText("Recovery email").fill("a@example.test");
    await page.getByRole("button", { name: "Save and send confirmation" }).click();
  }

  it("says a link was sent only when the server sent one", async () => {
    current = { available: true, email: null, confirmed: false };
    await saveAddress();

    await expect.element(page.getByText("We sent a link to your address.")).toBeVisible();
  });

  it("says the address was saved and offers a later resend when the link was throttled", async () => {
    current = { available: true, email: null, confirmed: false };
    setRecoveryEmail.mockRejectedValue({
      status: 429,
      body: { message: "x", code: "email_link_throttled" },
    });
    await saveAddress();

    await expect
      .element(page.getByText(/We saved your address. We sent a link a short time ago/))
      .toBeVisible();
    expect(page.getByText("We sent a link to your address.").elements()).toHaveLength(0);
  });

  it("says the address was saved but no link went out when delivery failed", async () => {
    current = { available: true, email: null, confirmed: false };
    setRecoveryEmail.mockRejectedValue({
      status: 502,
      body: { message: "x", code: "email_delivery_failed" },
    });
    await saveAddress();

    await expect.element(page.getByText(/we could not send the link/)).toBeVisible();
    expect(page.getByText("We sent a link to your address.").elements()).toHaveLength(0);
  });

  it("says nothing about a link when the same confirmed address is saved again", async () => {
    current = { available: true, email: "a@example.test", confirmed: true };
    setRecoveryEmail.mockResolvedValue({ email: "a@example.test", confirmed: true, sent: false });
    await render(RecoveryEmailSection);

    await page.getByRole("button", { name: "Change" }).click();
    await page.getByRole("button", { name: "Save and send confirmation" }).click();

    await expect.element(page.getByRole("button", { name: "Change" })).toBeVisible();
    expect(
      page
        .getByText(/link/)
        .elements()
        .filter((e) => e.closest("[role=status]"))
    ).toHaveLength(0);
  });
});
