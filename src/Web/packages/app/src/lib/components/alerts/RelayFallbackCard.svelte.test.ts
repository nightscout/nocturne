import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { ChannelType } from "@nocturne/api-client";
import type { RelayFallbackChannelsResponse } from "@nocturne/api-client";
import {
  pendingQuery,
  remoteCommand,
  remoteQuery,
  remoteQueryError,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";

let fallback: RelayFallbackChannelsResponse;
let fallbackQuery: RemoteQueryStub<RelayFallbackChannelsResponse>;
const saved = vi.fn();

vi.mock("#lib/api/generated/tenantAlertSettings.generated.remote.js", () => ({
  getRelayFallback: () => fallbackQuery,
  updateRelayFallback: remoteCommand((request) => saved(request)),
}));

vi.mock("#lib/api/generated/alertRules.generated.remote.js", () => ({
  getInAppRecipients: () =>
    remoteQuery(() => [{ subjectId: "0199a1b2-0000-7000-8000-00000000000a", name: "Alex" }]),
}));

vi.mock("svelte-sonner", () => ({ toast: { success: vi.fn(), error: vi.fn() } }));

import RelayFallbackCard from "./RelayFallbackCard.svelte";

describe("RelayFallbackCard", () => {
  beforeEach(() => {
    vi.resetAllMocks();
    fallbackQuery = remoteQuery(() => fallback);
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

  it.each([
    {
      read: "has not answered",
      query: () => pendingQuery<RelayFallbackChannelsResponse>(),
      text: /Loading fallback channels/,
    },
    {
      read: "failed",
      query: () => remoteQueryError<RelayFallbackChannelsResponse>(new Error("offline")),
      text: /Could not load the fallback channels/,
    },
  ])("does not say that no channel is set when the read $read", async ({ query, text }) => {
    fallbackQuery = query();
    await render(RelayFallbackCard, { canEdit: true });

    await expect.element(page.getByText(text)).toBeVisible();
    expect(page.getByTestId("relay-fallback-default").elements()).toHaveLength(0);
    expect(page.getByText(/at most 5/).elements()).toHaveLength(0);
  });

  it("keeps an address typed while a save runs as an edit that is not saved", async () => {
    let answer!: () => void;
    saved.mockReturnValueOnce(new Promise<void>((resolve) => (answer = resolve)));
    fallback = {
      ...fallback,
      channels: [{ channelType: ChannelType.Webhook, destination: "https://example.test/stored" }],
    };
    await render(RelayFallbackCard, { canEdit: true });
    const field = page.getByRole("textbox");
    const save = page.getByRole("button", { name: "Save" });

    await field.fill("https://example.test/first");
    await save.click();
    await field.fill("https://example.test/second");
    answer();

    await expect.element(save).toBeEnabled();
    await expect.element(field).toHaveValue("https://example.test/second");
    await save.click();

    await expect.poll(() => saved.mock.calls.length).toBe(2);
    expect(saved.mock.calls.map(([request]) => request.channels[0].destination)).toEqual([
      "https://example.test/first",
      "https://example.test/second",
    ]);
    await expect.poll(() => save.elements()).toHaveLength(0);
  });
});
