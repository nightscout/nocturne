import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";

import Harness from "./RecentEntriesCardHarness.test.svelte";

const FAILED = "Could not load the glucose readings. Reload the page to try again.";

describe("RecentEntriesCard", () => {
  it("shows an error, not the empty state, when the first read of the readings failed", async () => {
    await render(Harness, { failed: true });

    await expect.element(page.getByRole("status")).toMatchTextContent(FAILED);
    expect(page.getByText("No recent entries").elements()).toHaveLength(0);
  });

  it("shows the empty state when the readings loaded with none", async () => {
    await render(Harness, {});

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });

  it("shows the empty state of the readings it was given, whatever the store's read did", async () => {
    await render(Harness, { failed: true, entries: [] });

    await expect.element(page.getByText("No recent entries")).toBeVisible();
    expect(page.getByText(FAILED).elements()).toHaveLength(0);
  });
});
