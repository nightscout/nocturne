import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/generated/compressionLows.generated.remote.js", () => ({
  getSuggestions: () => remoteQuery(() => []),
  triggerDetection: remoteCommand(() => ({})),
}));
vi.mock("#lib/api/generated/rejectedUploads.generated.remote.js", () => ({
  getRejectedUploads: () => remoteQuery(() => undefined),
}));

import DataQualityPage from "./+page.svelte";

const erroneousReadings = () => page.getByRole("link", { name: "Erroneous readings" });

describe("data quality page", () => {
  it("links a member to the erroneous readings", async () => {
    pageState.data = {};

    await render(DataQualityPage, {});

    await expect.element(erroneousReadings()).toBeVisible();
    await expect.element(page.getByText("Pending review")).toBeVisible();
    await expect.element(page.getByText("0 events")).toBeVisible();
  });

  it("does not link a share to the erroneous readings, which the server refuses it", async () => {
    pageState.data = { isShareHost: true };

    await render(DataQualityPage, {});

    await expect.element(page.getByRole("link", { name: "Signal integrity" })).toBeVisible();
    await expect.element(erroneousReadings()).not.toBeInTheDocument();
    await expect
      .element(page.getByRole("link", { name: "Compression lows" }))
      .toMatchTextContent(/Not available with your access/);
    await expect
      .element(page.getByText(/Pending review|0 events|Run detection/))
      .not.toBeInTheDocument();
  });
});
