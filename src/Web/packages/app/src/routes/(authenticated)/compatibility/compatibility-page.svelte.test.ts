import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { userEvent } from "vitest/browser";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";

interface Read {
  analyses: unknown[];
  metrics: Record<string, number>;
  config: { nightscoutUrl: string };
  filters: { requestPath: string; requestMethod: string; overallMatch: string };
}

const read = $state<{ current: Read | undefined }>({ current: undefined });

const gotoMock = vi.hoisted(() => vi.fn());
const refreshMock = vi.hoisted(() => vi.fn());
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: gotoMock,
}));

const critical = {
  id: "a1",
  analysisTimestamp: "2026-01-02T03:04:05Z",
  requestMethod: "GET",
  requestPath: "/api/v1/entries",
  overallMatch: 3,
};

const readWith = (requestPath: string, analyses: unknown[] = []): Read => ({
  analyses,
  metrics: {
    totalRequests: 0,
    compatibilityScore: 0,
    criticalDifferences: 0,
    averageNocturneResponseTime: 0,
  },
  config: { nightscoutUrl: "" },
  filters: { requestPath, requestMethod: "", overallMatch: "" },
});

vi.mock("./data.remote", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getCompatibilityData: () => remoteQuery(() => read.current, { refresh: refreshMock }),
  };
});

import CompatibilityPage from "./+page.svelte";

describe("the compatibility filters", () => {
  beforeEach(() => {
    pageState.url = new URL("http://localhost/compatibility?requestPath=/api/v1/entries");
    read.current = readWith("/api/v1/entries");
  });

  it("starts with the filters the server accepted", async () => {
    await render(CompatibilityPage);

    await expect.element(page.getByLabelText("Request path")).toHaveValue("/api/v1/entries");
  });

  it("keeps what was typed when the same address is read again", async () => {
    await render(CompatibilityPage);
    const path = page.getByLabelText("Request path");
    await expect.element(path).toHaveValue("/api/v1/entries");

    await path.fill("/api/v3/treatments");
    read.current = readWith("/api/v1/entries");

    await expect.element(path).toHaveValue("/api/v3/treatments");
  });

  it("takes the new filters when the address changes", async () => {
    await render(CompatibilityPage);
    const path = page.getByLabelText("Request path");
    await expect.element(path).toHaveValue("/api/v1/entries");

    pageState.url = new URL("http://localhost/compatibility?requestPath=/api/v2/properties");
    read.current = readWith("/api/v2/properties");

    await expect.element(path).toHaveValue("/api/v2/properties");
  });
});

describe("the analysis list", () => {
  const opened: string[] = [];
  const recordOpen = (e: MouseEvent) => {
    const link = (e.target as Element).closest("a");
    if (!link) return;
    e.preventDefault();
    opened.push(link.getAttribute("href") ?? "");
  };

  beforeEach(() => {
    pageState.url = new URL("http://localhost/compatibility");
    read.current = readWith("", [critical]);
    opened.length = 0;
    gotoMock.mockReset();
    document.addEventListener("click", recordOpen);
  });

  afterEach(() => document.removeEventListener("click", recordOpen));

  it("opens an analysis from the keyboard alone", async () => {
    await render(CompatibilityPage);
    await expect.element(page.getByText("/api/v1/entries")).toBeVisible();

    expect(document.querySelectorAll("tr[tabindex]")).toHaveLength(0);
    for (let i = 0; i < 20 && document.activeElement?.tagName !== "A"; i++) await userEvent.tab();
    expect(document.activeElement?.getAttribute("href")).toBe("/compatibility/a1");
    await userEvent.keyboard("{Enter}");

    expect(opened).toEqual(["/compatibility/a1"]);
    expect(gotoMock).not.toHaveBeenCalled();
  });

  it("opens an analysis from a click anywhere on its row", async () => {
    await render(CompatibilityPage);

    await page.getByText("/api/v1/entries").click();

    expect(gotoMock).toHaveBeenCalledExactlyOnceWith("/compatibility/a1");
  });
});

describe("the live refresh", () => {
  const POLL_MS = 5000;

  beforeEach(() => {
    pageState.url = new URL("http://localhost/compatibility");
    read.current = readWith("");
    refreshMock.mockReset();
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval"] });
  });

  afterEach(() => vi.useRealTimers());

  it("refreshes the one query that loads the page on every tick", async () => {
    await render(CompatibilityPage);
    await expect.element(page.getByRole("button", { name: "Polling active" })).toBeVisible();

    vi.advanceTimersByTime(POLL_MS);
    expect(refreshMock).toHaveBeenCalledTimes(1);

    vi.advanceTimersByTime(POLL_MS * 2);
    expect(refreshMock).toHaveBeenCalledTimes(3);
  });

  it("stops refreshing once the page is left", async () => {
    const { unmount } = await render(CompatibilityPage);
    await expect.element(page.getByRole("button", { name: "Polling active" })).toBeVisible();

    await unmount();
    vi.advanceTimersByTime(POLL_MS * 3);

    expect(refreshMock).not.toHaveBeenCalled();
  });

  it("pauses and resumes the refresh with the toggle", async () => {
    await render(CompatibilityPage);

    await page.getByRole("button", { name: "Polling active" }).click();
    await expect.element(page.getByRole("button", { name: "Polling paused" })).toBeVisible();
    vi.advanceTimersByTime(POLL_MS * 3);
    expect(refreshMock).not.toHaveBeenCalled();

    await page.getByRole("button", { name: "Polling paused" }).click();
    await expect.element(page.getByRole("button", { name: "Polling active" })).toBeVisible();
    vi.advanceTimersByTime(POLL_MS);
    expect(refreshMock).toHaveBeenCalledTimes(1);
  });
});
