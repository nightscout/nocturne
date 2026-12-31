import { existsSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import { WITHOUT_A_GUIDE, productGuides, type ProductGuide } from "./product-guides.js";
import { product, PRODUCTS } from "./products.js";

const content = resolve(import.meta.dirname, "../../../../content");
const textOf = (href: string) => {
  const file = [`${content}${href}.svx`, `${content}${href}/index.svx`].find(existsSync);
  if (!file) throw new Error(`No docs page at ${href}`);
  return readFileSync(file, "utf8");
};
const { sources, views, alerts } = productGuides();
const all = [...sources, ...views, ...alerts];
const hrefOf = (name: string) => all.find((guide) => guide.name === name)?.href;

describe("the guides of the products", () => {
  it("go to the page that explains the product", () => {
    expect(hrefOf("Nightscout")).toBe("/docs/migrating-from-nightscout");
    expect(hrefOf("Loop")).toBe("/docs/connecting-apps/aid-app-keys");
    expect(hrefOf("Oura")).toBe("/docs/data-sources/oura");
    expect(hrefOf("Alexa")).toBe("/docs/connecting-apps/alexa");
    // Its first link, and not the overview of all bots.
    expect(hrefOf("Discord")).toBe("/docs/bots/discord");
  });

  it("are in the group of what the product does", () => {
    const names = (guides: readonly ProductGuide[]) => guides.map(({ name }) => name);
    expect(names(sources)).toContain("Loop");
    expect(names(views)).toContain("LoopFollow");
    expect(names(alerts)).toContain("Discord");
    expect(all).toHaveLength(new Set(names(all)).size);
    // The page about accounts is there one time, whoever gets the account.
    expect(all.filter(({ href }) => href === "/docs/sharing/members")).toHaveLength(1);
  });

  it("leave out a product that only the quick start or a general page mentions", () => {
    expect(hrefOf("Dexcom")).toBeUndefined();
    expect(all.map(({ href }) => href)).not.toContain("/docs/getting-started");
    for (const id of WITHOUT_A_GUIDE) expect(hrefOf(product(id).name)).toBeUndefined();
  });

  it("go to a page that names the product, when the product has a brand", () => {
    const branded = PRODUCTS.filter(({ name }) =>
      ["Loop", "Trio", "iAPS", "LoopFollow", "Alexa", "Discord", "Slack", "Telegram"].includes(name)
    );
    expect(branded).toHaveLength(8);
    for (const { name } of branded) expect(textOf(hrefOf(name)!)).toContain(name);
    for (const { href } of all) expect(textOf(href)).not.toBe("");
  });
});
