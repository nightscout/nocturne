import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import RelayEndingBanner from "./RelayEndingBanner.svelte";
import { formatLongDate } from "#lib/utils/formatting.js";

const graceUntil = "2026-12-28T09:00:00Z";

describe("RelayEndingBanner", () => {
  it("stays hidden when the server does not ask for it", async () => {
    await render(RelayEndingBanner, { notice: { show: false } });

    await expect.element(page.getByTestId("relay-ending-banner")).not.toBeInTheDocument();
  });

  it("counts down to the date the relay stops", async () => {
    await render(RelayEndingBanner, { notice: { show: true, graceUntil } });

    await expect
      .element(page.getByText(`Nocturne Relay stops on ${formatLongDate(graceUntil)}`))
      .toBeVisible();
  });

  it("names a failed payment the relay has not dated yet", async () => {
    await render(RelayEndingBanner, { notice: { show: true, paymentFailed: true } });

    await expect.element(page.getByText("A payment for Nocturne Relay failed")).toBeVisible();
    await expect.element(page.getByText(/continues to send alerts for now/)).toBeVisible();
  });

  it("says the relay stopped once it has", async () => {
    await render(RelayEndingBanner, { notice: { show: true, ended: true, graceUntil } });

    await expect.element(page.getByText("Nocturne Relay stopped")).toBeVisible();
    await expect.element(page.getByText(/send alerts through a different channel/)).toBeVisible();
  });

  it("asks the admin of the server to pay, and an owner to tell them", async () => {
    const admin = await render(RelayEndingBanner, {
      notice: { show: true, paymentFailed: true, serverAdmin: true },
    });
    await expect.element(page.getByText(/Pay for the plan in your Nocturne account/)).toBeVisible();
    admin.unmount();

    await render(RelayEndingBanner, {
      notice: { show: true, paymentFailed: true, serverAdmin: false },
    });
    await expect.element(page.getByText(/Tell the admin of this server/)).toBeVisible();
    await expect.element(page.getByText(/Pay for the plan/)).not.toBeInTheDocument();
  });
});
