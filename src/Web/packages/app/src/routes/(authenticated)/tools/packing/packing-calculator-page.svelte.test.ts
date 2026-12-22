import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { decodePackingEntries } from "./packing-link.js";

const goto = vi.hoisted(() => vi.fn());
const DOSE_HISTORY = { avgTdd: 40, completeDays: 9, doseHistoryFailed: false, eventIntervals: {} };
const NO_DOSE_HISTORY = { ...DOSE_HISTORY, avgTdd: null, completeDays: 0 };
let hints: typeof DOSE_HISTORY | typeof NO_DOSE_HISTORY = DOSE_HISTORY;

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

vi.mock("./packing.remote", () => ({
  getPackingHints: () => remoteQuery(() => hints),
}));

import PackingCalculatorPage from "./+page.svelte";

async function packedEntries() {
  await page.getByRole("button", { name: "Generate packing list" }).click();
  const url = new URL(String(goto.mock.lastCall?.[0]), "http://localhost");
  return decodePackingEntries(url.searchParams.get("d"));
}

describe("packing calculator page", () => {
  beforeEach(() => {
    goto.mockReset();
    hints = DOSE_HISTORY;
  });

  it("says from how many complete days the average comes, and asks for no number", async () => {
    render(PackingCalculatorPage, {});

    await expect.element(page.getByText("This average uses 9 complete days")).toBeVisible();
    await expect.element(page.getByLabelText("Average total daily dose")).not.toBeInTheDocument();
  });

  it("asks for the dose when no day is complete, and packs insulin by the number entered", async () => {
    hints = NO_DOSE_HISTORY;
    render(PackingCalculatorPage, {});

    await expect
      .element(page.getByText("There is no dose history for a complete day"))
      .toBeVisible();
    const dose = page.getByLabelText("Average total daily dose");
    await expect.element(dose).toHaveValue(null);
    await expect.element(page.getByText("0u")).not.toBeInTheDocument();
    expect((await packedEntries()).map((entry) => entry.i)).not.toContain("rapid-pens");

    await dose.fill("40");

    // 40 u for 7 days with half as much again to spare is 420 u, in containers of 300 u.
    await expect.element(page.getByText("600u total")).toBeVisible();
    expect(await packedEntries()).toContainEqual(
      expect.objectContaining({ i: "rapid-pens", q: 2 })
    );
  });

  it("says that the dose history could not be read, not that there is none", async () => {
    hints = { ...NO_DOSE_HISTORY, doseHistoryFailed: true };
    render(PackingCalculatorPage, {});

    await expect.element(page.getByText("Could not read your dose history.")).toBeVisible();
    await expect
      .element(page.getByText("There is no dose history for a complete day"))
      .not.toBeInTheDocument();
    await expect.element(page.getByLabelText("Average total daily dose")).toBeVisible();
  });

  it("makes a link that names each supply by its id and holds no label text", async () => {
    render(PackingCalculatorPage, {});

    const generate = page.getByRole("button", { name: "Generate packing list" });
    await expect.element(generate).toBeEnabled();
    await generate.click();

    expect(goto).toHaveBeenCalledOnce();
    const url = new URL(String(goto.mock.calls[0][0]), "http://localhost");
    const entries = decodePackingEntries(url.searchParams.get("d"));
    expect(entries.length).toBeGreaterThan(0);
    for (const entry of entries) {
      expect(entry.l).toBeUndefined();
      expect(entry.i).toMatch(/^[a-z]+(-[a-z]+)*$/);
    }
    expect(entries.map((entry) => entry.c)).toContain("insulin");
    expect(entries.map((entry) => entry.i)).toContain("rapid-pens");
  });
});
