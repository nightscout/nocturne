import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";

vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getV4ApiLimits: () => remoteQuery(() => ({ maxDateSpanDays: 366 })),
}));

import Harness from "./ReportsFilterSidebar.test-harness.svelte";

/**
 * Resolves when the sheet has slid in. A click checks its target on pointerdown only, so a button
 * that moves before mouseup takes no click.
 */
async function sheetOpened() {
  const sheet = page.getByRole("dialog");
  await expect.element(sheet).toBeVisible();
  await Promise.all(
    sheet
      .element()
      .getAnimations()
      .map((animation) => animation.finished)
  );
}

describe("ReportsFilterSidebar", () => {
  it("seeds the default range's preset and dates from the resolved range", async () => {
    await render(Harness);

    const preset = page.getByRole("button", { name: "14 Days" });
    await expect.element(preset.first()).toBeVisible();
    expect(preset.first().element().className).toContain("bg-primary");
    expect(page.getByRole("button", { name: "7 Days" }).first().element().className).not.toContain(
      "bg-primary"
    );

    await expect.element(page.getByText("Select dates")).not.toBeInTheDocument();
  });

  it("seeds an explicit custom range and selects no preset", async () => {
    await render(Harness, {
      props: { customFrom: "2026-01-01", customTo: "2026-01-10" },
    });

    const fourteenDays = page.getByRole("button", { name: "14 Days" });
    await expect.element(fourteenDays.first()).toBeVisible();
    expect(fourteenDays.first().element().className).not.toContain("bg-primary");

    await expect.element(page.getByText("Select dates")).not.toBeInTheDocument();
  });

  it("shows a report's filters below the range, starting them on open and writing them on Apply", async () => {
    const log: string[] = [];
    await render(Harness, { props: { extensionLog: log } });

    await expect.element(page.getByLabelText("Report filter", { exact: true })).toBeVisible();
    expect(log).toEqual(["begin"]);

    await sheetOpened();
    await page.getByRole("button", { name: "Apply filters" }).click();
    await expect.poll(() => log).toEqual(["begin", "apply"]);
  });

  it("clears a report's filters on Reset", async () => {
    const log: string[] = [];
    await render(Harness, { props: { extensionLog: log } });

    await sheetOpened();
    await page.getByRole("button", { name: "Reset" }).click();
    await expect.poll(() => log).toEqual(["begin", "reset"]);
  });

  it("refuses to apply a custom range longer than the API limit", async () => {
    await render(Harness, {
      props: { customFrom: "2025-01-01", customTo: "2026-01-02" },
    });

    await expect.element(page.getByRole("alert")).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Apply filters" })).toBeDisabled();
  });

  it("applies a custom range of exactly the API limit", async () => {
    await render(Harness, {
      props: { customFrom: "2025-01-01", customTo: "2026-01-01" },
    });

    await expect.element(page.getByRole("button", { name: "Apply filters" })).toBeEnabled();
    await expect.element(page.getByRole("alert")).not.toBeInTheDocument();
  });
});
