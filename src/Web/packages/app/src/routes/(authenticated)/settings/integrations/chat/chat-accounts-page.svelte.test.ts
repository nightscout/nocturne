import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import type { ChatIdentityLinkResponse } from "@nocturne/api-client";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const held = vi.hoisted(() => ({
  links: [] as unknown[],
  unread: undefined as unknown,
  config: {} as Record<string, unknown>,
  setDefault: vi.fn(),
  updateLink: vi.fn(),
  initiateDiscordLink: vi.fn(),
  initiateRelayDiscord: vi.fn(),
}));

vi.mock("#lib/api/generated/chatIdentities.generated.remote.js", () => ({
  getLinks: () => held.unread ?? remoteQuery(() => held.links),
  setDefault: held.setDefault,
  updateLink: held.updateLink,
  revokeLink: vi.fn(),
}));

vi.mock("./discord.remote", () => ({
  getDiscordConfig: () => remoteQuery(() => held.config),
  initiateDiscordLink: held.initiateDiscordLink,
  initiateRelayDiscord: held.initiateRelayDiscord,
}));

import ChatAccountsPage from "./+page.svelte";

const link = (platform: string, over: Partial<ChatIdentityLinkResponse> = {}) => ({
  id: `link-${platform}`,
  platform,
  platformUserId: `${platform}-user`,
  label: `label-${platform}`,
  displayName: `On ${platform}`,
  isDefault: false,
  isOwnedByCaller: true,
  ...over,
});

const relay = (over: Record<string, unknown> = {}) => ({
  withdrawn: false,
  connectCode: "K7Q2.M9XD",
  canAddBot: false,
  unheldUserIds: [],
  ...over,
});

/** The row of a link, found by the display name it shows. */
const row = (platform: string) =>
  page
    .getByTestId("chat-account")
    .filter({ has: page.getByText(`On ${platform}`, { exact: true }) });

beforeEach(() => {
  held.links = [];
  held.config = { discordApplicationId: null, isOauthConfigured: false, relay: null };
  held.setDefault.mockReset().mockResolvedValue(undefined);
  held.updateLink.mockReset().mockResolvedValue(undefined);
  held.initiateDiscordLink.mockReset();
  held.initiateRelayDiscord.mockReset();
});

describe("the chat accounts page", () => {
  it.each([
    ["discord", "Discord"],
    ["slack", "Slack"],
    ["telegram", "Telegram"],
    ["whatsapp", "WhatsApp"],
  ])("shows a %s link with its own platform's name and logo", async (platform, name) => {
    held.links = [link(platform)];
    await render(ChatAccountsPage, {});

    const account = row(platform);
    await expect.element(account).toMatchTextContent(`· ${name} ${platform}-user`);
    expect(account.element().querySelector("img")?.getAttribute("src")).toBe(
      `/logos/${platform}.png`
    );
  });

  it("sets the default on the platform account of the row", async () => {
    held.links = [link("discord", { isDefault: true }), link("telegram")];
    await render(ChatAccountsPage, {});

    await expect.element(row("discord").getByText("Default", { exact: true })).toBeVisible();
    await expect.element(row("discord").getByTitle("Set as default")).not.toBeInTheDocument();
    await row("telegram").getByTitle("Set as default").click();

    expect(held.setDefault).toHaveBeenCalledExactlyOnceWith("link-telegram");
  });

  it("names both ways to link when there is no link yet", async () => {
    await render(ChatAccountsPage, {});

    await expect.element(page.getByText("To link Discord, use the Discord section")).toBeVisible();
    await expect.element(page.getByText("send /connect to the Nocturne bot")).toBeVisible();
  });

  it("says why the default could not be set", async () => {
    held.setDefault.mockRejectedValue({ status: 409, body: { message: "That link is gone." } });
    held.links = [link("telegram")];
    await render(ChatAccountsPage, {});

    await row("telegram").getByTitle("Set as default").click();

    await expect.element(page.getByRole("alert")).toMatchTextContent("That link is gone.");
  });

  it("offers no change on the link of another member", async () => {
    held.links = [link("slack", { isOwnedByCaller: false, platformUserId: undefined })];
    await render(ChatAccountsPage, {});

    await expect.element(row("slack")).toMatchTextContent("· Slack");
    await expect.element(row("slack").getByRole("button")).not.toBeInTheDocument();
  });

  it("warns about a missing relay link only on a Discord account", async () => {
    held.links = [
      link("discord", { platformUserId: "1100" }),
      link("telegram", { platformUserId: "1100" }),
    ];
    held.config.relay = relay({ unheldUserIds: ["1100"] });
    await render(ChatAccountsPage, {});

    await expect.element(row("discord")).toMatchTextContent("Nocturne Relay has no link");
    await expect.element(row("telegram")).not.toMatchTextContent("Nocturne Relay has no link");
  });
});

describe("the edit of a chat account", () => {
  async function edit(field: string, text: string) {
    held.links = [link("telegram")];
    await render(ChatAccountsPage, {});
    await row("telegram").getByTitle("Edit").click();
    await page.getByLabelText(field).fill(text);
  }
  const save = page.getByRole("button", { name: "Save" });

  it.each([
    ["Label", "Enter a label."],
    ["Display name", "Enter a display name."],
  ])("holds the save of a cleared %s, and says why", async (field, reason) => {
    await edit(field, " ");

    await expect.element(page.getByText(reason)).toBeVisible();
    await expect.element(save).toBeDisabled();

    await page.getByLabelText(field).fill("lily");

    await expect.element(page.getByText(reason)).not.toBeInTheDocument();
    await expect.element(save).toBeEnabled();
    expect(held.updateLink).not.toHaveBeenCalled();
  });

  it("saves both texts, without the space around them", async () => {
    await edit("Display name", " Lily ");
    await save.click();

    expect(held.updateLink).toHaveBeenCalledExactlyOnceWith({
      id: "link-telegram",
      request: { label: "label-telegram", displayName: "Lily" },
    });
    await expect.element(save).not.toBeInTheDocument();
  });
});

describe("the Discord section", () => {
  it("starts the link, and says why it could not", async () => {
    held.config.isOauthConfigured = true;
    held.initiateDiscordLink.mockResolvedValue({ error: "Not configured here." });
    await render(ChatAccountsPage, {});

    await page.getByRole("button", { name: "Link my Discord account" }).click();

    await expect.element(page.getByRole("alert")).toMatchTextContent("Not configured here.");
    expect(held.initiateRelayDiscord).not.toHaveBeenCalled();
  });

  it.each([
    ["Link my Discord account", "link"],
    ["Add to a Discord server", "install"],
  ])("goes through the relay for %s", async (name, purpose) => {
    held.config.relay = relay({ canAddBot: true });
    held.initiateRelayDiscord.mockResolvedValue({ refused: "busy" });
    await render(ChatAccountsPage, {});

    await page.getByRole("button", { name }).click();

    await expect.element(page.getByRole("alert")).toMatchTextContent("Nocturne Relay is busy.");
    expect(held.initiateRelayDiscord).toHaveBeenCalledExactlyOnceWith(purpose);
  });

  it("offers the invite of the server's own Discord application", async () => {
    held.config.discordApplicationId = "1100000000000000001";
    await render(ChatAccountsPage, {});

    await expect
      .element(page.getByRole("link", { name: "Open Discord invite" }))
      .toHaveAttribute("href", expect.stringContaining("client_id=1100000000000000001"));
  });
});

describe("a list that is not read", () => {
  afterEach(() => {
    held.unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    held.unread = pendingQuery();
    await render(ChatAccountsPage, {});

    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
    expect(page.getByText("No chat accounts linked yet").elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    held.unread = remoteQueryError(new Error("no answer"));
    await render(ChatAccountsPage, {});

    await expect.element(page.getByText(/Could not load the chat accounts/)).toBeVisible();
    expect(page.getByText("No chat accounts linked yet").elements()).toHaveLength(0);
  });
});
