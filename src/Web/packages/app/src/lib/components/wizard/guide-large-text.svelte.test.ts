import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import {
  guide,
  QuestionScreen,
  SetupPicture,
  SiteHeader,
} from "@nocturne/web-test-sources/guide-question";
import "@nocturne/web-test-sources/guide-question.css";

/* The portal's own tests have no browser that lays out text. */

const root = document.documentElement;

/** The container that the guide puts around each of its screens. */
function guideRoot(): HTMLElement {
  const target = document.createElement("div");
  target.className = "@container px-4";
  document.body.append(target);
  return target;
}

/** The words that stand on more than one line. */
function brokenWords(within: Element): string[] {
  const words: string[] = [];
  const texts = document.createTreeWalker(within, NodeFilter.SHOW_TEXT);
  for (let node = texts.nextNode(); node; node = texts.nextNode()) {
    if (node.parentElement!.closest(".sr-only, [aria-hidden=true]")) continue;
    for (const { 0: word, index } of node.textContent!.matchAll(/[\p{L}\p{N}]+/gu)) {
      const range = document.createRange();
      range.setStart(node, index);
      range.setEnd(node, index + word.length);
      const lines = [...range.getClientRects()].filter(({ width }) => width > 0);
      if (new Set(lines.map(({ top }) => Math.round(top))).size > 1) words.push(word);
    }
  }
  return words;
}

describe.each([320, 390])("on a phone that is %i pixels wide", (width) => {
  let target: HTMLElement;
  beforeEach(async () => {
    await page.viewport(width, 800);
    target = guideRoot();
    guide.clear();
  });
  afterEach(() => {
    root.style.fontSize = "";
    target.remove();
    guide.clear();
  });

  it.each(["start", "glucose", "pump", "people", "more", "server"])(
    "breaks no word of the answers at 200% text: %s",
    async (id) => {
      root.style.fontSize = "200%";
      guide.answer("insulin", ["pump"]);
      guide.answer("hosting", ["self-hosted"]);
      await render(QuestionScreen, { target, props: { id } });
      await expect.poll(() => target.querySelectorAll("[data-tile]").length).toBeGreaterThan(1);

      expect(brokenWords(target)).toEqual([]);
      for (const control of target.querySelectorAll("[role=checkbox], [data-choice-dot]")) {
        const box = control.getBoundingClientRect();
        const words = control.closest("label, [role=radio]")!.querySelector(".font-medium")!;
        expect(words.getBoundingClientRect().top).toBeGreaterThanOrEqual(box.bottom);
      }
    }
  );

  it("breaks no name in the picture of the setup at 200% text", async () => {
    root.style.fontSize = "200%";
    guide.answer("more", ["myfitnesspal"]);
    await render(SetupPicture, { target, props: {} });
    await expect.element(page.getByText("MyFitnessPal")).toBeVisible();
    expect(brokenWords(target)).toEqual([]);
  });

  it.each([100, 125, 150, 175, 200])(
    "keeps the name of the site off the menu button at %i% text",
    async (size) => {
      root.style.fontSize = `${size}%`;
      await render(SiteHeader, { target, props: {} });
      const link = target.querySelector("a")!;
      const menu = page.getByRole("button", { name: "Toggle menu" }).element();
      const name = link.querySelector("span")!;
      const end = Math.max(link.getBoundingClientRect().right, name.getBoundingClientRect().right);
      expect(end).toBeLessThan(menu.getBoundingClientRect().left);
      expect(menu.getBoundingClientRect().right).toBeLessThanOrEqual(width);
      // The logo says it too, so the link always has a name.
      expect(link.querySelector("img")!.alt).toBe("Nocturne");
      if (size === 100) expect(name.getBoundingClientRect().width).toBeGreaterThan(0);
    }
  );

  it("has the words of an answer beside its logo at the normal size", async () => {
    await render(QuestionScreen, { target, props: { id: "more" } });
    const tile = target.querySelector("[data-tile]")!.getBoundingClientRect();
    const words = target.querySelector("label .font-medium")!.getBoundingClientRect();
    expect(words.left).toBeGreaterThan(tile.right);
    expect(words.top).toBeLessThan(tile.bottom);
  });
});
