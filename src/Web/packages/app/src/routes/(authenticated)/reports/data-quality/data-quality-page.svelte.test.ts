import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

let suggestions: { id: string; status: string }[] = [];
let detect: () => unknown = () => ({});

vi.mock("#lib/api/generated/compressionLows.generated.remote.js", () => ({
  getSuggestions: () => remoteQuery(() => suggestions),
  triggerDetection: remoteCommand(() => detect()),
}));
vi.mock("#lib/api/generated/rejectedUploads.generated.remote.js", () => ({
  getRejectedUploads: () => remoteQuery(() => undefined),
}));

import DataQualityPage from "./+page.svelte";

const erroneousReadings = () => page.getByRole("link", { name: "Erroneous readings" });

describe("data quality page", () => {
  beforeEach(() => {
    suggestions = [];
  });

  it("says what accepting does to statistics beside the items that wait for review", async () => {
    pageState.data = {};
    suggestions = [{ id: "22222222-2222-2222-2222-222222222222", status: "Pending" }];

    await render(DataQualityPage, {});

    await expect.element(page.getByText("You have 1 item waiting for review")).toBeVisible();
    await expect.element(page.getByText(/If you accept one, statistics do not use/)).toBeVisible();
  });

  it("links a member to the erroneous readings", async () => {
    pageState.data = {};

    await render(DataQualityPage, {});

    await expect.element(erroneousReadings()).toBeVisible();
  });

  it("does not link a share to the erroneous readings, which the server refuses it", async () => {
    pageState.data = { isShareHost: true };

    await render(DataQualityPage, {});

    await expect.element(page.getByRole("link", { name: "Signal integrity" })).toBeVisible();
    await expect.element(erroneousReadings()).not.toBeInTheDocument();
  });

  describe("run detection", () => {
    const run = () => page.getByRole("button", { name: "Run detection" });

    it.each([[["glucose.read", "reports.read"]], [undefined]])(
      "is not offered to a viewer with the scopes %s",
      async (effectivePermissions) => {
        pageState.data = { effectivePermissions };

        await render(DataQualityPage, {});

        await expect.element(page.getByText("Pending review")).toBeVisible();
        await expect.element(run()).not.toBeInTheDocument();
        await expect.element(page.getByText(/Manually scan/)).not.toBeInTheDocument();
      }
    );

    it("says why it failed, until it runs again", async () => {
      pageState.data = { effectivePermissions: ["glucose.readwrite"] };
      detect = () => Promise.reject({ status: 403, body: { message: "Forbidden" } });

      await render(DataQualityPage, {});
      await page.getByLabelText("Start date").fill("2026-03-01");
      await run().click();
      await expect
        .element(page.getByRole("alert"))
        .toMatchTextContent("To run detection, you must have the glucose.readwrite permission.");

      detect = () => ({ totalSuggestionsCreated: 2, nightsProcessed: 1 });
      await run().click();
      await expect.element(page.getByText(/Found 2 compression/)).toBeVisible();
      await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    });
  });
});
