import { createRawSnippet } from "svelte";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { Button } from "#lib/components/ui/button/index.js";

const sentence =
  "Insulin Delivery shows the totals for the full range, and it does not use the filters of this page";
const children = createRawSnippet(() => ({ render: () => `<span>${sentence}</span>` }));

describe("an inline link button with a sentence on a phone", () => {
  let width: number;
  let height: number;
  beforeEach(async () => {
    [width, height] = [window.innerWidth, window.innerHeight];
    await page.viewport(360, 800);
  });
  afterEach(() => page.viewport(width, height));

  it.each([
    ["inline", "block"],
    ["inline", "flex"],
    ["inline-xs", "block"],
    ["inline-xs", "flex"],
  ] as const)("wraps inside the screen: size %s in a %s", async (size, display) => {
    const { container } = await render(Button, { href: "/", variant: "link", size, children });
    container.style.display = display;

    const link = page.getByRole("link", { name: sentence });
    await expect.element(link).toBeVisible();
    const box = link.element().getBoundingClientRect();
    expect(box.right).toBeLessThanOrEqual(360);
    expect(box.height).toBeGreaterThan(30);
    expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(360);
  });
});
