import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { ChannelType, RelayHold } from "@nocturne/api-client";
import RelayDownBanner from "./RelayDownBanner.svelte";
import { formatDayTime } from "#lib/utils/formatting.js";

const since = "2026-12-14T14:05:00Z";

describe("RelayDownBanner", () => {
  it("stays hidden while the relay sends alerts", async () => {
    await render(RelayDownBanner, { status: { show: false } });

    await expect.element(page.getByTestId("relay-down-banner")).not.toBeInTheDocument();
  });

  it("says since when the relay is not reachable and where alerts go", async () => {
    await render(RelayDownBanner, {
      status: {
        show: true,
        hold: RelayHold.NotReachable,
        since,
        fallbackChannels: [ChannelType.InApp, ChannelType.ResendEmail],
      },
    });

    await expect
      .element(
        page.getByText(`Nocturne Relay stopped at ${formatDayTime(since)}.`, {
          exact: false,
        })
      )
      .toBeVisible();
    await expect.element(page.getByText(/Alerts go to these channels: In-app and/)).toBeVisible();
  });

  it("says when no other channel gets the alerts", async () => {
    await render(RelayDownBanner, {
      status: { show: true, hold: RelayHold.PlanEnded, fallbackChannels: [] },
    });

    await expect
      .element(page.getByText(/The Nocturne Relay plan of this server has ended/))
      .toBeVisible();
    await expect.element(page.getByText(/No other channel gets alerts/)).toBeVisible();
  });
});
