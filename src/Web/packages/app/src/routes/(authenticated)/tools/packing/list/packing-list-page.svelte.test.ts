import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { encodeBase64Utf8 } from "#lib/utils/index.js";
import { decodePackingEntries, type PackingEntry } from "../packing-link.js";

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: vi.fn((url: string) => {
    pageState.url = new URL(url) as typeof pageState.url;
    pageState.shallow = null;
    return Promise.resolve();
  }),
}));

import PackingListPage from "./+page.svelte";

function listUrl(items: Array<Record<string, unknown>>) {
  const encoded = encodeURIComponent(encodeBase64Utf8(JSON.stringify(items)));
  return new URL(`http://localhost/tools/packing/list?d=${encoded}`) as typeof pageState.url;
}

const packed = (label: string) => page.getByRole("checkbox", { name: `Packed: ${label}` });

describe("packing list page", () => {
  beforeEach(() => {
    pageState.url = listUrl([
      { c: "Supplies", l: "Test strips", q: 2 },
      { c: "Supplies", l: "Pen needles", q: 10 },
    ]);
  });

  it("keeps a packed item packed after the page is loaded again", async () => {
    const first = await render(PackingListPage, {});
    await packed("Test strips").click();
    await expect.element(page.getByText("1/2 packed")).toBeVisible();
    first.unmount();

    await render(PackingListPage, {});

    await expect.element(packed("Test strips")).toBeChecked();
    await expect.element(packed("Pen needles")).not.toBeChecked();
    await expect.element(page.getByText("1/2 packed")).toBeVisible();
  });

  it("does not bring back a parameter that the address no longer shows", async () => {
    const shown = new URL(pageState.url.href);
    pageState.url.searchParams.set("coach", "tour");
    pageState.shallow = { params: null, route: null, url: shown };
    await render(PackingListPage, {});

    await packed("Test strips").click();

    await expect.element(page.getByText("1/2 packed")).toBeVisible();
    expect([...pageState.url.searchParams.keys()]).toEqual(["d"]);
  });

  it("agrees with the count on any packed flag a link carries", async () => {
    pageState.url = listUrl([
      { c: "Supplies", l: "Test strips", q: 2, p: true as unknown as 1 },
      { c: "Supplies", l: "Pen needles", q: 10 },
    ]);
    await render(PackingListPage, {});

    await expect.element(packed("Test strips")).toBeChecked();
    await expect.element(page.getByText("1/2 packed")).toBeVisible();
  });

  it("keeps packed items with their own row when another item is removed", async () => {
    await render(PackingListPage, {});
    await packed("Pen needles").click();

    await page.getByRole("button", { name: "Remove Test strips" }).click();

    await expect.element(packed("Pen needles")).toBeChecked();
    await expect.element(page.getByText("All packed")).toBeVisible();
  });

  it("says everything is packed with the suitcase alone, and no wash behind the title", async () => {
    const header = page.getByTestId("packing-header");
    await render(PackingListPage, {});
    await expect.poll(() => header.element().querySelectorAll("canvas").length).toBe(1);

    await packed("Test strips").click();
    await packed("Pen needles").click();

    await expect.element(page.getByText("All packed")).toBeVisible();
    expect(header.element().querySelectorAll("canvas")).toHaveLength(1);
  });

  it("pins the header so the suitcase stays in view while ticking", async () => {
    await render(PackingListPage, {});

    const header = page.getByTestId("packing-header").element();
    expect(getComputedStyle(header).position).toBe("sticky");
    expect(header.className).toContain("top-(--app-sticky-top,0px)");
    expect(header.className).toContain("lg:top-[calc(var(--app-sticky-top,0px)_+_1.5rem)]");
  });

  describe("for a link that carries ids", () => {
    const savedEntries = (): PackingEntry[] =>
      decodePackingEntries(pageState.url.searchParams.get("d"));

    it("shows the catalogue's names for the category and the item", async () => {
      pageState.url = listUrl([{ c: "testing", i: "test-strips", q: 2 }]);
      await render(PackingListPage, {});

      await expect.element(page.getByText("Testing", { exact: true })).toBeVisible();
      await expect.element(packed("Test strips")).toBeVisible();
      await expect.element(page.getByRole("textbox")).toHaveValue("Test strips");
    });

    it("shows a custom row under one Custom card, whichever way the link names it", async () => {
      pageState.url = listUrl([
        { c: "custom", l: "Spare pen needles", q: 1 },
        { c: "Custom", l: "Glucose gel", q: 1 },
      ]);
      await render(PackingListPage, {});

      await expect.element(page.getByText("Custom", { exact: true })).toBeVisible();
      expect(page.getByText("Custom", { exact: true }).elements()).toHaveLength(1);
      await expect.element(packed("Spare pen needles")).toBeVisible();
      await expect.element(packed("Glucose gel")).toBeVisible();
    });

    it("keeps the typed text and drops the id when a person renames an item", async () => {
      pageState.url = listUrl([{ c: "testing", i: "test-strips", q: 2 }]);
      await render(PackingListPage, {});

      const field = page.getByRole("textbox");
      await field.fill("Strips for the pump");
      await userEvent.keyboard("{Enter}");

      await expect
        .poll(() => savedEntries())
        .toEqual([{ c: "testing", i: undefined, l: "Strips for the pump", q: 2, p: undefined }]);
      expect(savedEntries()[0].i).toBeUndefined();
    });

    it("shows nothing for an id the catalogue does not know, and the other rows still show", async () => {
      pageState.url = listUrl([
        { c: "testing", i: "retired-item", q: 1 },
        { c: "testing", i: "lancets", q: 1 },
      ]);
      await render(PackingListPage, {});

      await expect.element(packed("Lancets")).toBeVisible();
      await expect.element(page.getByText("0/1 packed")).toBeVisible();
    });
  });
});
