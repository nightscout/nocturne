import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, onTestFinished, vi } from "vitest";
import { page as pageState } from "$app/state";

vi.mock("#lib/api/generated/metadatas.generated.remote.js", () => ({
  getV4ApiLimits: () => remoteQuery(() => ({ maxDateSpanDays: 366 })),
}));

const visited = vi.hoisted(() => ({ urls: [] as string[] }));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: (url: string) => {
    visited.urls.push(url);
    return Promise.resolve();
  },
}));

import { overlayFocused } from "#lib/test-utils/overlay-focus.js";
import Harness from "./ReportsFilterSidebar.test-harness.svelte";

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

    await overlayFocused();
    await page.getByRole("button", { name: "Apply filters" }).click();
    await expect.poll(() => log).toEqual(["begin", "apply"]);
  });

  it.each(["Apply filters", "Reset"])("writes %s onto the address that is shown", async (name) => {
    pageState.url = new URL("http://localhost/reports/treatments?days=7&edit=1");
    pageState.shallow = {
      params: null,
      route: null,
      url: new URL("http://localhost/reports/treatments?days=7&category=bolus"),
    };
    onTestFinished(() => {
      pageState.url = new URL("http://localhost");
      pageState.shallow = null;
    });
    await render(Harness, { props: { extensionLog: [] } });
    await overlayFocused();
    visited.urls = [];
    await page.getByRole("button", { name }).click();

    await expect.poll(() => visited.urls).toHaveLength(1);
    const search = new URL(visited.urls[0]!, "http://localhost").searchParams;
    expect(search.has("edit")).toBe(false);
    expect(search.get("category")).toBe("bolus");
    expect(search.has("from")).toBe(true);
  });

  it("clears a report's filters on Reset", async () => {
    const log: string[] = [];
    await render(Harness, { props: { extensionLog: log } });

    await overlayFocused();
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

describe("the today mark, for a viewer whose date differs from the patient's", () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["Date"], now: Date.UTC(2026, 2, 15, 10, 30) });
  });
  afterEach(() => {
    vi.useRealTimers();
    pageState.data = {};
  });

  it.each([
    ["Pacific/Kiritimati", "2026-03-16"],
    ["Pacific/Niue", "2026-03-14"],
  ])("is on the patient's today in %s", async (reportTimeZone, today) => {
    pageState.data = { reportTimeZone };
    await render(Harness, { props: { customFrom: "2026-03-10", customTo: "2026-03-12" } });

    await vi.waitFor(() =>
      expect(
        [...document.querySelectorAll("[data-bits-day][data-today]")].map((day) =>
          day.getAttribute("data-value")
        )
      ).toEqual([today])
    );
  });
});
