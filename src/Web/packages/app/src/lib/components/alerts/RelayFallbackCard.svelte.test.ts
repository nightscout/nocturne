import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { ChannelType } from "@nocturne/api-client";
import type { RelayFallbackChannelsResponse } from "@nocturne/api-client";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const ALEX = "0199a1b2-0000-7000-8000-00000000000a";
const SAM = "0199a1b2-0000-7000-8000-00000000000b";

let fallback: RelayFallbackChannelsResponse;
const saved = vi.fn();

vi.mock("#lib/api/generated/tenantAlertSettings.generated.remote.js", () => ({
  getRelayFallback: () => remoteQuery(() => fallback),
  updateRelayFallback: remoteCommand((request) => saved(request)),
}));

vi.mock("#lib/api/generated/alertRules.generated.remote.js", () => ({
  getInAppRecipients: () =>
    remoteQuery(() => [
      { subjectId: ALEX, name: "Alex" },
      { subjectId: SAM, name: "Sam" },
    ]),
}));

vi.mock("svelte-sonner", () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

import { toast } from "svelte-sonner";
import RelayFallbackCard from "./RelayFallbackCard.svelte";

describe("RelayFallbackCard", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    fallback = {
      channels: [],
      allowedChannelTypes: [ChannelType.InApp, ChannelType.Webhook, ChannelType.ResendEmail],
    };
  });

  it("says the owners get the alert in the app while no fallback channel is set", async () => {
    await render(RelayFallbackCard, { canEdit: false });

    await expect.element(page.getByTestId("relay-fallback-default")).toBeVisible();
    expect(page.getByRole("button", { name: "Webhook" }).elements()).toHaveLength(0);
  });

  it("says which fallback channels use the web app, and that the owners always get the alert", async () => {
    fallback = {
      ...fallback,
      channels: [
        { channelType: ChannelType.Webhook, destination: "https://example.test/hook" },
        { channelType: ChannelType.ResendEmail, destination: "care@example.test" },
      ],
      throughWebAppChannelTypes: [ChannelType.ResendEmail],
    };
    await render(RelayFallbackCard, { canEdit: false });

    await expect
      .element(page.getByText(/The owners of this site also get it in the app/))
      .toBeVisible();
    expect(page.getByTestId("relay-fallback-web-app").elements()).toHaveLength(1);
  });

  it("shows a member who was not sent the addresses the kinds of channel, and no field", async () => {
    fallback = {
      ...fallback,
      channels: [
        { channelType: ChannelType.Webhook },
        { channelType: ChannelType.ResendEmail },
        { channelType: ChannelType.InApp },
      ],
    };
    await render(RelayFallbackCard, { canEdit: false });

    const rows = page.getByTestId("relay-fallback-channel");
    await expect.element(rows.nth(2)).toBeVisible();
    expect(rows.elements().map((row) => row.textContent?.trim())).toEqual([
      "Webhook",
      "Email",
      "In-app",
    ]);
    expect(page.getByRole("textbox").elements()).toHaveLength(0);
    expect(page.getByText(/is required/).elements()).toHaveLength(0);
  });

  it("saves a webhook fallback only once its URL is valid", async () => {
    await render(RelayFallbackCard, { canEdit: true });

    await page.getByRole("button", { name: "Webhook" }).click();
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
    await page.getByRole("textbox").fill("https://example.test/hook");
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .poll(() => saved.mock.calls[0]?.[0])
      .toEqual({
        channels: [{ channelType: ChannelType.Webhook, destination: "https://example.test/hook" }],
      });
  });

  it("removes the channel whose Remove button was pressed", async () => {
    const first = { channelType: ChannelType.Webhook, destination: "https://one.example.test" };
    const second = { channelType: ChannelType.Webhook, destination: "https://two.example.test" };
    fallback = { ...fallback, channels: [first, second] };
    await render(RelayFallbackCard, { canEdit: true });

    await page.getByRole("button", { name: "Remove fallback channel" }).nth(1).click();

    await expect.element(page.getByRole("textbox")).toHaveValue("https://one.example.test");
    await page.getByRole("button", { name: "Save" }).click();
    await expect.poll(() => saved.mock.calls[0]?.[0]).toEqual({ channels: [first] });
  });

  it("sets the member picked on the channel it was picked for", async () => {
    fallback = {
      ...fallback,
      channels: [
        { channelType: ChannelType.InApp, destination: ALEX },
        { channelType: ChannelType.InApp, destination: ALEX },
      ],
    };
    await render(RelayFallbackCard, { canEdit: true });

    await page.getByLabelText("Recipient").nth(1).click();
    await page.getByRole("option", { name: "Sam" }).click();

    await expect.element(page.getByLabelText("Recipient").nth(1)).toHaveTextContent("Sam");
    await expect.element(page.getByLabelText("Recipient").nth(0)).toHaveTextContent("Alex");
    await page.getByRole("button", { name: "Save" }).click();
    await expect
      .poll(() => saved.mock.calls[0]?.[0])
      .toEqual({
        channels: [
          { channelType: ChannelType.InApp, destination: ALEX },
          { channelType: ChannelType.InApp, destination: SAM },
        ],
      });
  });

  it("says that a save failed, and keeps what was typed", async () => {
    saved.mockRejectedValueOnce(new Error("offline"));
    await render(RelayFallbackCard, { canEdit: true });
    await page.getByRole("button", { name: "Webhook" }).click();
    await page.getByRole("textbox").fill("https://example.test/hook");

    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .poll(() => vi.mocked(toast.error).mock.calls)
      .toEqual([["Could not save the fallback channels. Try again."]]);
    expect(toast.success).not.toHaveBeenCalled();
    await expect.element(page.getByRole("textbox")).toHaveValue("https://example.test/hook");
    await expect.element(page.getByRole("button", { name: "Save" })).toBeEnabled();
  });
});
