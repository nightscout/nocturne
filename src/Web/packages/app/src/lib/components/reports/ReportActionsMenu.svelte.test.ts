import type {} from "@vitest/browser-playwright";
import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import ReportActionsMenu from "./ReportActionsMenu.svelte";
import { printReport } from "./print/report-print.svelte";

async function printFlow(): Promise<boolean> {
  await printReport();
  return true;
}

afterEach(async () => {
  vi.restoreAllMocks();
  await cdp().send("Emulation.setEmulatedMedia", { media: "screen" });
});

async function choose(name: string) {
  await page.getByRole("button", { name: "Report actions" }).click();
  await page.getByRole("menuitem", { name }).click();
}

describe("ReportActionsMenu", () => {
  it("lists the report's links, then printing and Filters", async () => {
    await render(ReportActionsMenu, {
      print: printFlow,
      openFilters: () => {},
      links: [{ label: "Open as custom report", href: "/reports/custom/new?template=agp" }],
    });

    await page.getByRole("button", { name: "Report actions" }).click();

    const items = page.getByRole("menuitem").elements();
    expect(items.map((item) => item.textContent?.trim())).toEqual([
      "Open as custom report",
      "Print or save PDF",
      "Filters",
    ]);
    expect(items[0].getAttribute("href")).toBe("/reports/custom/new?template=agp");
  });

  it("offers no Filters where the report does not read the shared range", async () => {
    await render(ReportActionsMenu, { print: printFlow });

    await page.getByRole("button", { name: "Report actions" }).click();

    await expect.element(page.getByRole("menuitem", { name: "Print or save PDF" })).toBeVisible();
    expect(page.getByRole("menuitem", { name: "Filters" }).query()).toBeNull();
  });

  it("opens the Filters panel", async () => {
    const openFilters = vi.fn();
    await render(ReportActionsMenu, { print: printFlow, openFilters });

    await choose("Filters");

    expect(openFilters).toHaveBeenCalledOnce();
  });

  it("says nothing until the print dialog has closed", async () => {
    await render(ReportActionsMenu, { print: printFlow });

    await expect.element(page.getByRole("button", { name: "Report actions" })).toBeVisible();
    await expect.element(page.getByText("Sent to print")).not.toBeInTheDocument();
  });

  it("notes the print was sent once the dialog returns", async () => {
    const print = vi.spyOn(window, "print").mockImplementation(() => {});
    await render(ReportActionsMenu, { print: printFlow });

    await choose("Print or save PDF");

    await expect.element(page.getByText("Sent to print")).toBeVisible();
    expect(print).toHaveBeenCalledOnce();
  });

  it("says nothing when the print dialog never opened", async () => {
    await render(ReportActionsMenu, { print: async () => false });

    await choose("Print or save PDF");

    await expect.element(page.getByText("Sent to print")).not.toBeInTheDocument();
  });

  it("keeps the note off the printed page", async () => {
    vi.spyOn(window, "print").mockImplementation(() => {});
    await render(ReportActionsMenu, { print: printFlow });
    await choose("Print or save PDF");
    await expect.element(page.getByText("Sent to print")).toBeVisible();

    await cdp().send("Emulation.setEmulatedMedia", { media: "print" });

    await expect.element(page.getByText("Sent to print")).not.toBeVisible();
  });
});
