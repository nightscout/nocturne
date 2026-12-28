import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browser_page } from "vitest/browser";
import { page } from "$app/state";

const { confirm_discord_link, confirm_relay_link, relay_claim, goto } = vi.hoisted(() => ({
  confirm_discord_link: vi.fn(),
  confirm_relay_link: vi.fn(),
  relay_claim: { current: undefined as unknown },
  goto: vi.fn(),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

const live = $state({ error: undefined as unknown });
const refresh = vi.fn(async () => {
  live.error = undefined;
});
const claim_query = <T>(read: () => T) =>
  remoteQuery(() => (live.error === undefined ? read() : undefined), {
    error: () => live.error,
    refresh: () => refresh(),
  });

vi.mock("./finalize.remote", () => ({
  getDiscordLinkClaim: () => claim_query(() => ({ discordUsername: "linked-account" })),
  confirmDiscordLink: confirm_discord_link,
  getRelayDiscordClaim: () => claim_query(() => relay_claim.current),
  confirmRelayDiscordLink: confirm_relay_link,
}));

import FinalizePage from "./+page.svelte";

describe("finalizing a Discord link", () => {
  beforeEach(() => {
    page.data.isAuthenticated = true;
    page.data.isHandedOffSession = false;
    page.url = new URL(
      "http://localhost/auth/bot/discord/finalize?claim=signed-claim"
    ) as typeof page.url;
    confirm_discord_link.mockReset();
    live.error = undefined;
  });

  it.each([
    ["the API is down", "", { status: 503, body: { message: "Service Unavailable" } }],
    ["the network drops", "", new TypeError("Failed to fetch")],
    ["the API is down for a relayed claim", "&state=signed", { status: 502, body: {} }],
  ])("offers the same link again when %s", async (_name, state, failure) => {
    page.url = new URL(
      `http://localhost/auth/bot/discord/finalize?claim=signed-claim${state}`
    ) as typeof page.url;
    relay_claim.current = { purpose: "link", discordUsername: "linked-account" };
    live.error = failure;
    await render(FinalizePage);

    await expect
      .element(
        browser_page.getByText("Nocturne could not check the link. Wait a minute and try again.")
      )
      .toBeVisible();
    expect(
      browser_page.getByText("This link has expired", { exact: false }).elements()
    ).toHaveLength(0);
    await browser_page.getByRole("button", { name: "Try again" }).click();

    await expect.element(browser_page.getByRole("button", { name: "Link account" })).toBeVisible();
  });

  it("says the link has expired when the claim is refused", async () => {
    live.error = { status: 403, body: { message: "Forbidden" } };
    await render(FinalizePage);

    await expect
      .element(browser_page.getByText("This link has expired", { exact: false }))
      .toBeVisible();
    expect(browser_page.getByRole("button", { name: "Try again" }).elements()).toHaveLength(0);
  });

  it.each([
    [409, "This Discord account is already linked to another member."],
    [400, "This link is expired or invalid. Try again from Settings."],
    [500, "We could not complete the Discord link. If the link expired, try again from Settings."],
  ])("tells the member why a %i refusal linked nothing", async (status, message) => {
    confirm_discord_link.mockRejectedValue({ status, body: { message: "server wording" } });
    await render(FinalizePage);

    await browser_page.getByRole("button", { name: "Link account" }).click();

    await expect.element(browser_page.getByText(message)).toBeVisible();
    await expect.element(browser_page.getByText("Discord account linked")).not.toBeInTheDocument();
  });

  it("tells a session that started from a sign-in link to sign in again", async () => {
    confirm_discord_link.mockRejectedValue({
      status: 403,
      body: { message: "server wording", code: "sign_in_required" },
    });
    await render(FinalizePage);

    await browser_page.getByRole("button", { name: "Link account" }).click();

    await expect
      .element(
        browser_page.getByText(
          "Sign in again to do this. This session started from a sign-in link."
        )
      )
      .toBeVisible();
  });

  it("offers a handed-off session a sign-in in place of Link account", async () => {
    page.data.isHandedOffSession = true;
    await render(FinalizePage);

    await expect
      .element(browser_page.getByText("Sign in again to link your Discord account."))
      .toBeVisible();
    expect(browser_page.getByRole("button", { name: "Link account" }).elements()).toHaveLength(0);
    expect(confirm_discord_link).not.toHaveBeenCalled();
  });

  it("sends a visitor with no session to sign in, returning to the claim", async () => {
    page.data.isAuthenticated = false;
    goto.mockClear();
    await render(FinalizePage);

    await vi.waitFor(() =>
      expect(goto).toHaveBeenCalledWith(
        `/auth/login?returnUrl=${encodeURIComponent("/auth/bot/discord/finalize?claim=signed-claim")}`,
        { replace: true }
      )
    );
  });
});

describe("finalizing a Discord sign-in through Nocturne Relay", () => {
  const relayed = (query: string) =>
    (page.url = new URL(`http://localhost/auth/bot/discord/finalize?${query}`) as typeof page.url);

  beforeEach(() => {
    page.data.isAuthenticated = true;
    page.data.isHandedOffSession = false;
    confirm_discord_link.mockReset();
    confirm_relay_link.mockReset();
  });

  it("asks the member to confirm the account, then links it with the claim and the state", async () => {
    relayed("state=l.x.n.s&claim=relay-claim");
    relay_claim.current = { purpose: "link", discordUsername: "dana" };
    confirm_relay_link.mockResolvedValue({ label: "dana", displayName: "Dana" });
    await render(FinalizePage);

    await expect.element(browser_page.getByText("@dana")).toBeVisible();
    await browser_page.getByRole("button", { name: "Link account" }).click();

    await expect.element(browser_page.getByText("Discord account linked")).toBeVisible();
    expect(confirm_relay_link).toHaveBeenCalledExactlyOnceWith({
      claim: "relay-claim",
      state: "l.x.n.s",
    });
    expect(confirm_discord_link).not.toHaveBeenCalled();
  });

  it("says the bot was added when the relay added it to a server", async () => {
    relayed("state=i.x.n.s&claim=relay-claim");
    relay_claim.current = { purpose: "install", guildId: "1300000000000000001" };
    await render(FinalizePage);

    await expect.element(browser_page.getByText("Bot added to your Discord server")).toBeVisible();
    expect(browser_page.getByRole("button", { name: "Link account" }).elements()).toHaveLength(0);
  });

  it("cannot complete a claim that is not the member's to finish", async () => {
    relayed("state=l.x.n.s&claim=relay-claim");
    relay_claim.current = null;
    await render(FinalizePage);

    await expect.element(browser_page.getByText("Cannot complete this link")).toBeVisible();
  });

  it.each([
    ["access_denied", "You did not give access in Discord."],
    ["failed", "Discord did not complete the request."],
  ])("explains a sign-in the relay reports as %s", async (error, sentence) => {
    relayed(`state=l.x.n.s&error=${error}`);
    await render(FinalizePage);

    await expect.element(browser_page.getByText(sentence)).toBeVisible();
  });

  it("asks a handed-off session to sign in before the claim is read", async () => {
    page.data.isHandedOffSession = true;
    relayed("state=l.x.n.s&claim=relay-claim");
    relay_claim.current = { purpose: "link", discordUsername: "dana" };
    await render(FinalizePage);

    await expect
      .element(browser_page.getByText("Sign in again to link your Discord account."))
      .toBeVisible();
    expect(browser_page.getByText("@dana").elements()).toHaveLength(0);
  });

  it("returns a visitor with no session to the claim and its state after sign-in", async () => {
    page.data.isAuthenticated = false;
    relayed("state=l.x.n.s&claim=relay-claim");
    goto.mockClear();
    await render(FinalizePage);

    await vi.waitFor(() =>
      expect(goto).toHaveBeenCalledWith(
        `/auth/login?returnUrl=${encodeURIComponent("/auth/bot/discord/finalize?claim=relay-claim&state=l.x.n.s")}`,
        { replace: true }
      )
    );
  });
});
