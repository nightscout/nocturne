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
          status: "delivered",
          reason: RelayFallbackReason.NoStatus,
        },
      ],
      startedAt,
      endedAt: null,
    });

    await expect
      .element(
        page.getByText(/Webhook got this alert because Discord channel uses\s+Nocturne Relay/)
      )
      .toBeVisible();
    await expect
      .element(page.getByText("Nocturne Relay sent no status in 60 seconds"))
      .toBeVisible();
    await expect.element(page.getByText("(Sent)")).toBeVisible();
  });
});
