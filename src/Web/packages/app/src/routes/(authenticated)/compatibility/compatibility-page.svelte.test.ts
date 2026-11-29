import { beforeEach, describe, expect, it, vi } from "vitest";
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

const readWith = (requestPath: string): Read => ({
  analyses: [],
  metrics: { totalRequests: 0, compatibilityScore: 0, criticalDifferences: 0, averageNocturneResponseTime: 0 },
  config: { nightscoutUrl: "" },
  filters: { requestPath, requestMethod: "", overallMatch: "" },
});

vi.mock("./data.remote", () => ({
  getCompatibilityData: () => ({
    get current() {
      return read.current;
    },
  }),
  getCompatibilityMetrics: async () => ({}),
  getCompatibilityAnalyses: async () => [],
}));

import CompatibilityPage from "./+page.svelte";

describe("the compatibility filters", () => {
  beforeEach(() => {
    pageState.url = new URL("http://localhost/compatibility?requestPath=/api/v1/entries");
    read.current = readWith("/api/v1/entries");
  });

  it("starts with the filters the server accepted", async () => {
    render(CompatibilityPage);

    await expect.element(page.getByLabelText("Request path")).toHaveValue("/api/v1/entries");
  });

  it("keeps what was typed when the same address is read again", async () => {
    render(CompatibilityPage);
    const path = page.getByLabelText("Request path");
    await expect.element(path).toHaveValue("/api/v1/entries");

    await path.fill("/api/v3/treatments");
    read.current = readWith("/api/v1/entries");

    await expect.element(path).toHaveValue("/api/v3/treatments");
  });

  it("takes the new filters when the address changes", async () => {
    render(CompatibilityPage);
    const path = page.getByLabelText("Request path");
    await expect.element(path).toHaveValue("/api/v1/entries");

    pageState.url = new URL("http://localhost/compatibility?requestPath=/api/v2/properties");
    read.current = readWith("/api/v2/properties");

    await expect.element(path).toHaveValue("/api/v2/properties");
  });
});
