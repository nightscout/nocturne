import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { decodePackingEntries } from "./packing-link.js";

const goto = vi.hoisted(() => vi.fn());

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

vi.mock("./packing.remote", () => ({
  getPackingHints: () => remoteQuery(() => ({ avgTdd: 40, eventIntervals: {} })),
}));

import PackingCalculatorPage from "./+page.svelte";

describe("packing calculator page", () => {
  beforeEach(() => {
    goto.mockReset();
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
