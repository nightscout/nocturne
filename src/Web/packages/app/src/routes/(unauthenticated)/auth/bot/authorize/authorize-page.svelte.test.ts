import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browser_page } from "vitest/browser";
import { page } from "$app/state";

const { claim_link, refresh } = vi.hoisted(() => ({ claim_link: vi.fn(), refresh: vi.fn() }));

const live = $state({ error: undefined as unknown });

vi.mock("../bot.remote", () => ({
  getBotAuthorizeContext: () => remoteQuery(() => ({ mode: "tenant", isAuthenticated: true })),
  buildTenantRedirectUrl: vi.fn(),
}));

vi.mock("#lib/api/generated/chatIdentities.generated.remote.js", () => ({
  getPending: () =>
    remoteQuery(() => (live.error === undefined ? { platform: "discord" } : undefined), {
      error: () => live.error,
      refresh: () => refresh(),
    }),
  claimLink: claim_link,
}));

import AuthorizePage from "./+page.svelte";

describe("confirming a chat link", () => {
  beforeEach(() => {
    page.url = new URL(
      "http://localhost/auth/bot/authorize?state=pending-token"
    ) as typeof page.url;
    page.data.isHandedOffSession = false;
    live.error = undefined;
    claim_link.mockReset();
    refresh.mockReset();
  });

  it.each([
    [409, "This chat account is already linked to another member."],
    [400, "This link is expired or invalid. Run /connect in your chat app again."],
    [500, "Failed to link account. Try again."],
  ])("tells the member why a %i refusal linked nothing", async (status, message) => {
    claim_link.mockRejectedValue({ status, body: { message: "server wording" } });
    await render(AuthorizePage);

    await browser_page.getByRole("button", { name: "Connect" }).click();

    await expect.element(browser_page.getByText(message)).toBeVisible();
    expect(claim_link).toHaveBeenCalledExactlyOnceWith({ token: "pending-token" });
  });

  it("offers a handed-off session a sign-in in place of Connect", async () => {
    page.data.isHandedOffSession = true;
    await render(AuthorizePage);

    await expect
      .element(browser_page.getByText("Sign in again to connect your chat account."))
      .toBeVisible();
    expect(browser_page.getByRole("button", { name: "Connect" }).elements()).toHaveLength(0);
    expect(claim_link).not.toHaveBeenCalled();
  });

  it("says the link is expired when the API does not know it", async () => {
    live.error = { status: 404, body: { message: "Not found" } };
    await render(AuthorizePage);

    await expect
      .element(
        browser_page.getByText(
          "This link is expired or invalid. Run /connect in your chat app again."
        )
      )
      .toBeVisible();
    expect(browser_page.getByRole("button", { name: "Try again" }).elements()).toHaveLength(0);
  });

  it.each([
    ["the API is down", { status: 503, body: { message: "Service Unavailable" } }],
    ["the network drops", new TypeError("Failed to fetch")],
  ])("offers the same link again when %s", async (_name, failure) => {
    live.error = failure;
    refresh.mockImplementation(async () => {
      live.error = undefined;
    });
    await render(AuthorizePage);

    await expect
      .element(
        browser_page.getByText("Nocturne could not check the link. Wait a minute and try again.")
      )
      .toBeVisible();
    await browser_page.getByRole("button", { name: "Try again" }).click();

    await expect.element(browser_page.getByRole("button", { name: "Connect" })).toBeVisible();
  });
});
