import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

let detect: () => unknown = () => ({});
const answers = vi.hoisted(() => ({
  suggestions: [] as { status: string }[],
  rejected: undefined as { pagination: { total: number } } | undefined,
}));

vi.mock("#lib/api/generated/compressionLows.generated.remote.js", () => ({
  getSuggestions: () => remoteQuery(() => answers.suggestions),
  triggerDetection: remoteCommand(() => detect()),
}));
vi.mock("#lib/api/generated/rejectedUploads.generated.remote.js", () => ({
  getRejectedUploads: () => remoteQuery(() => answers.rejected),
}));

import DataQualityPage from "./+page.svelte";

const user = { name: "Anna" };
const list = () => page.getByRole("list");

/** The sub-reports listed, by the last part of their address. */
async function listed() {
  await expect.element(page.getByRole("link", { name: "Compression lows" })).toBeVisible();
  return list()
    .getByRole("link")
    .elements()
    .map((link) => link.getAttribute("href")?.replace("/reports/data-quality/", ""));
}

describe("data quality page", () => {
  beforeEach(() => {
    answers.suggestions = [];
    answers.rejected = undefined;
  });

  it("says what accepting does to statistics beside the items that wait for review", async () => {
    pageState.data = { user, effectivePermissions: ["glucose.read"] };
    answers.suggestions = [{ status: "Pending" }];

    await render(DataQualityPage, {});

    await expect.element(page.getByText("You have 1 item waiting for review")).toBeVisible();
    await expect.element(page.getByText(/If you accept one, statistics do not use/)).toBeVisible();
  });

  it("lists every sub-report for an owner, with their counts", async () => {
    answers.suggestions = [{ status: "Accepted" }, { status: "Pending" }, { status: "Pending" }];
    answers.rejected = { pagination: { total: 3 } };
    pageState.data = { user, effectivePermissions: ["*"] };

    await render(DataQualityPage, {});

    expect(await listed()).toEqual([
      "compression-lows",
      "erroneous-readings",
      "gaps",
      "sensor-integrity",
      "cgm-comparison",
      "rejected-uploads",
    ]);
    await expect
      .element(page.getByRole("link", { name: "Compression lows" }))
      .toMatchTextContent(/1 event\s+· 2 pending/);
    await expect
      .element(page.getByRole("link", { name: "Rejected uploads" }))
      .toMatchTextContent("3 records");
    await expect
      .element(page.getByRole("link", { name: "Review now" }))
      .toHaveAttribute("href", "/reports/data-quality/compression-lows");
  });

  it("leaves the rejected uploads out when the server refuses them", async () => {
    pageState.data = { user, effectivePermissions: ["*"] };

    await render(DataQualityPage, {});

    expect(await listed()).not.toContain("rejected-uploads");
  });

  it("lists only what a share can open", async () => {
    pageState.data = {
      user: null,
      isShareHost: true,
      effectivePermissions: ["glucose.read", "reports.read"],
    };

    await render(DataQualityPage, {});

    expect(await listed()).toEqual(["compression-lows", "sensor-integrity", "cgm-comparison"]);
    await expect
      .element(page.getByRole("link", { name: "Compression lows" }))
      .toMatchTextContent(/Not available with your access/);
    await expect
      .element(page.getByText(/Pending review|0 events|Run detection/))
      .not.toBeInTheDocument();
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
      await expect.element(page.getByText(/2 compression lows found/)).toBeVisible();
      await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
    });
  });
});
