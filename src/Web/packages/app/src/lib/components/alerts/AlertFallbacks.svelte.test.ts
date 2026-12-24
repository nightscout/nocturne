import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { ChannelType, RelayFallbackReason } from "@nocturne/api-client";
import AlertFallbacks from "./AlertFallbacks.svelte";

const startedAt = "2026-12-14T14:00:00Z";

describe("AlertFallbacks", () => {
  it("shows nothing for an alert that did not fall back", async () => {
    await render(AlertFallbacks, { fallbacks: [], startedAt, endedAt: null });

    await expect.element(page.getByTestId("alert-fallbacks")).not.toBeInTheDocument();
  });

  it("names the channel that got the alert, the relay channel it replaced and why", async () => {
    await render(AlertFallbacks, {
      fallbacks: [
        {
          at: "2026-12-14T14:01:00Z",
          channelType: ChannelType.Webhook,
          fromChannelType: ChannelType.DiscordChannel,
          fromViaRelay: true,
          status: "delivered",
          reason: RelayFallbackReason.NoStatus,
        },
      ],
      startedAt,
      endedAt: null,
    });

    await expect
      .element(page.getByText("Webhook got this alert because Discord channel uses Nocturne Relay"))
      .toBeVisible();
    await expect
      .element(page.getByText("No status came back in 60 seconds."))
      .toBeVisible();
    await expect.element(page.getByText("(Sent)")).toBeVisible();
  });

  it("does not name Nocturne Relay for an alert the server's own bot did not send", async () => {
    const { container } = await render(AlertFallbacks, {
      fallbacks: [
        {
          at: "2026-12-14T14:01:00Z",
          channelType: ChannelType.InApp,
          fromChannelType: ChannelType.TelegramGroup,
          fromViaRelay: false,
          status: "delivered",
          reason: RelayFallbackReason.SendFailed,
        },
      ],
      startedAt,
      endedAt: null,
    });

    await expect.element(page.getByText(/because Telegram group did not send it/)).toBeVisible();
    expect(container.textContent).not.toContain("Relay");
  });
});
