import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const read = vi.hoisted(() => ({ analysis: {} as Record<string, unknown> }));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: vi.fn(),
  afterNavigate: vi.fn(),
}));
vi.mock("../data.remote", () => ({
  getAnalysisDetail: () => remoteQuery(() => ({ analysis: read.analysis })),
}));

import AnalysisDetailPage from "./+page.svelte";

describe("the analysis detail error card", () => {
  beforeEach(() => {
    pageState.params = { id: "a1" };
  });

  it("shows one fixed sentence for an analysis that failed, not text the server sent", async () => {
    read.analysis = {
      id: "a1",
      hasError: true,
      errorMessage: "Could not connect to mongodb://owner:hunter2@db.example/ns",
      discrepancies: [],
    };

    await render(AnalysisDetailPage);

    await expect.element(page.getByText("The comparison failed.")).toBeVisible();
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
  });

  it("shows no error card for an analysis that did not fail", async () => {
    read.analysis = { id: "a1", hasError: false, discrepancies: [] };

    await render(AnalysisDetailPage);

    await expect.element(page.getByText("Overview")).toBeVisible();
    await expect.element(page.getByText(/The comparison failed/)).not.toBeInTheDocument();
  });
});
