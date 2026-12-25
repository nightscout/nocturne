import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

let suggestions: { id: string; status: string }[] = [];

vi.mock("#lib/api/generated/compressionLows.generated.remote.js", () => ({
  getSuggestions: () => remoteQuery(() => suggestions),
  triggerDetection: remoteCommand(() => ({})),
}));
vi.mock("#lib/api/generated/rejectedUploads.generated.remote.js", () => ({
  getRejectedUploads: () => remoteQuery(() => undefined),
}));

import DataQualityPage from "./+page.svelte";

const erroneousReadings = () => page.getByRole("link", { name: "Erroneous readings" });
const gaps = () => page.getByRole("link", { name: "Gaps and late data" });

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

  it("links a member to the erroneous readings and the gaps", async () => {
    pageState.data = {};

    await render(DataQualityPage, {});

    await expect.element(erroneousReadings()).toBeVisible();
    await expect.element(gaps()).toHaveAttribute("href", "/reports/data-quality/gaps");
  });

  it("does not link a share to the pages that the server refuses it", async () => {
    pageState.data = { isShareHost: true };

    await render(DataQualityPage, {});

    await expect.element(page.getByRole("link", { name: "Signal integrity" })).toBeVisible();
    await expect.element(erroneousReadings()).not.toBeInTheDocument();
    await expect.element(gaps()).not.toBeInTheDocument();
  });
});
