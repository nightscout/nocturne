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

const ALEX = "0199a1b2-0000-7000-8000-00000000000a";
const SAM = "0199a1b2-0000-7000-8000-00000000000b";

let fallback: RelayFallbackChannelsResponse;
let fallbackQuery: RemoteQueryStub<RelayFallbackChannelsResponse>;
const saved = vi.fn();

vi.mock("#lib/api/generated/tenantAlertSettings.generated.remote.js", () => ({
  getRelayFallback: () => fallbackQuery,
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
    vi.resetAllMocks();
    fallbackQuery = remoteQuery(() => fallback);
    fallback = {
      channels: [],
      allowedChannelTypes: [ChannelType.InApp, ChannelType.Webhook, ChannelType.ResendEmail],
    };
  });

  it("says the owners get the alert in the app while no fallback channel is set", async () => {
    await render(RelayFallbackCard, { canEdit: false, used: true });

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
    await render(RelayFallbackCard, { canEdit: false, used: true });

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
    await render(RelayFallbackCard, { canEdit: false, used: true });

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
    await render(RelayFallbackCard, { canEdit: true, used: true });

    await page.getByRole("button", { name: "Webhook" }).click();
    await expect.element(page.getByRole("button", { name: "Save" })).toBeDisabled();
    await page.getByRole("textbox", { name: "Webhook URL" }).fill("https://example.test/hook");
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .poll(() => saved.mock.calls[0]?.[0])
      .toEqual({
        channels: [
          {
            channelType: ChannelType.Webhook,
            destination: "https://example.test/hook",
            secret: "",
          },
        ],
      });
  });

  it("shows a stored channel that no rule uses now, and nothing when none is stored", async () => {
    const { container, unmount } = await render(RelayFallbackCard, { canEdit: true, used: false });
    expect(container.querySelector("[data-testid=relay-fallback-card]")).toBeNull();
    await unmount();

    fallback = {
      ...fallback,
      channels: [{ channelType: ChannelType.Webhook, destination: "https://example.test/hook" }],
    };
    await render(RelayFallbackCard, { canEdit: true, used: false });
    await expect.element(page.getByTestId("relay-fallback-channel")).toBeVisible();

    await page.getByRole("button", { name: "Remove fallback channel" }).click();
    await page.getByRole("button", { name: "Save" }).click();
    await expect.poll(() => saved.mock.calls[0]?.[0]).toEqual({ channels: [] });
  });

  describe("the signing secret of a webhook", () => {
    const url = "https://example.test/hook";
    const secretField = () => page.getByLabelText("Signing secret (optional)");
    const save = () => page.getByRole("button", { name: "Save" }).click();
    const sent = () => saved.mock.calls[0]?.[0].channels;

    beforeEach(async () => {
      fallback = {
        ...fallback,
        channels: [
          { channelType: ChannelType.Webhook, destination: url, hasSecret: true },
          { channelType: ChannelType.ResendEmail, destination: "care@example.test" },
        ],
      };
      await render(RelayFallbackCard, { canEdit: true, used: true });
    });

    it("is offered for a webhook only, and says that one is saved", async () => {
      await expect.element(secretField()).toHaveAttribute("placeholder", "Saved. Type to replace");
      expect(secretField().elements()).toHaveLength(1);
    });

    it("is kept by a save that changes another channel", async () => {
      await page.getByRole("button", { name: "Remove fallback channel" }).nth(1).click();
      await save();

      await expect
        .poll(sent)
        .toEqual([{ channelType: ChannelType.Webhook, destination: url, secret: undefined }]);
    });

    it("is sent when it is typed in, and removed on request", async () => {
      await page.getByRole("button", { name: "Remove", exact: true }).click();
      await save();
      await expect.poll(() => sent()?.[0].secret).toBe("");

      saved.mockClear();
      await secretField().fill("shared");
      await save();
      await expect.poll(() => sent()?.[0].secret).toBe("shared");
    });

    it("does not follow the webhook to another URL", async () => {
      await page.getByRole("textbox", { name: "Webhook URL" }).fill(`${url}/2`);
      await save();

      await expect.poll(() => sent()?.[0].secret).toBe("");
    });
  });

  it("removes the channel whose Remove button was pressed", async () => {
    const first = { channelType: ChannelType.Webhook, destination: "https://one.example.test" };
    const second = { channelType: ChannelType.Webhook, destination: "https://two.example.test" };
    fallback = { ...fallback, channels: [first, second] };
    await render(RelayFallbackCard, { canEdit: true, used: true });

    await page.getByRole("button", { name: "Remove fallback channel" }).nth(1).click();

    await expect
      .element(page.getByRole("textbox", { name: "Webhook URL" }))
      .toHaveValue("https://one.example.test");
    await page.getByRole("button", { name: "Save" }).click();
    await expect
      .poll(() => saved.mock.calls[0]?.[0])
      .toEqual({ channels: [{ ...first, secret: "" }] });
  });

  it("sets the member picked on the channel it was picked for", async () => {
    fallback = {
      ...fallback,
      channels: [
        { channelType: ChannelType.InApp, destination: ALEX },
        { channelType: ChannelType.InApp, destination: ALEX },
      ],
    };
    await render(RelayFallbackCard, { canEdit: true, used: true });

    await page.getByLabelText("Recipient").nth(1).click();
    await page.getByRole("option", { name: "Sam" }).click();

    await expect.element(page.getByLabelText("Recipient").nth(1)).toHaveTextContent("Sam");
    await expect.element(page.getByLabelText("Recipient").nth(0)).toHaveTextContent("Alex");
    await page.getByRole("button", { name: "Save" }).click();
    await expect
      .poll(() => saved.mock.calls[0]?.[0])
      .toEqual({
        channels: [
          { channelType: ChannelType.InApp, destination: ALEX, secret: "" },
          { channelType: ChannelType.InApp, destination: SAM, secret: "" },
        ],
      });
  });

  it("says that a save failed, and keeps what was typed", async () => {
    saved.mockRejectedValueOnce(new Error("offline"));
    await render(RelayFallbackCard, { canEdit: true, used: true });
    await page.getByRole("button", { name: "Webhook" }).click();
    await page.getByRole("textbox", { name: "Webhook URL" }).fill("https://example.test/hook");

    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .poll(() => vi.mocked(toast.error).mock.calls)
      .toEqual([["Could not save the fallback channels. Try again."]]);
    expect(toast.success).not.toHaveBeenCalled();
    await expect
      .element(page.getByRole("textbox", { name: "Webhook URL" }))
      .toHaveValue("https://example.test/hook");
    await expect.element(page.getByRole("button", { name: "Save" })).toBeEnabled();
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
    await render(RelayFallbackCard, { canEdit: true, used: true });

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
    await render(RelayFallbackCard, { canEdit: true, used: true });
    const field = page.getByRole("textbox", { name: "Webhook URL" });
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
