import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { liveCatalogue } from "./catalogue.fixtures.js";
import ColumnPicker from "./ColumnPicker.svelte";
import { Report, type FiguresBlock } from "./report.svelte.js";

async function figures() {
  const report = new Report(liveCatalogue);
  report.add("figures");
  const block = (): FiguresBlock => {
    const b = report.blocks[1];
    if (b.kind !== "figures") throw new Error("figures");
    return b;
  };
  report.setSource(block(), "glucose_statistics");
  await render(ColumnPicker, {
    props: { report, target: block(), heading: "Figures to show", more: "More figures" },
  });
  return { report, block };
}

describe("the figures and columns a block shows", () => {
  it("adds and removes a figure shown only when named, listed apart from the dataset's own", async () => {
    const { block } = await figures();
    const own = block().columns.length;

    await expect
      .element(page.getByRole("checkbox", { name: "Glycemic risk index" }))
      .not.toBeInTheDocument();
    await page.getByRole("button", { name: "More figures" }).click();
    await page.getByRole("checkbox", { name: "Glycemic risk index" }).click();

    expect(block().columns).toHaveLength(own + 1);
    expect(block().columns.at(-1)).toBe("gri");
    await expect
      .element(page.getByRole("button", { name: "More figures (1 shown)" }))
      .toBeInTheDocument();

    await page.getByRole("checkbox", { name: "Glycemic risk index" }).click();
    expect(block().columns).not.toContain("gri");
    expect(block().columns).toHaveLength(own);
  });

  it("keeps every other named figure in its place when one is switched", async () => {
    const { report, block } = await figures();
    report.toggleColumn(block(), "mage");
    report.toggleColumn(block(), "gri");
    const named = [...block().columns];

    await page.getByRole("checkbox", { name: "GMI" }).click();
    expect(block().columns).toEqual(named.filter((c) => c !== "gmi"));

    await page.getByRole("checkbox", { name: "GMI" }).click();
    expect(block().columns).toEqual(named);
    expect(block().columns.slice(-2)).toEqual(["gri", "mage"]);
  });
});
