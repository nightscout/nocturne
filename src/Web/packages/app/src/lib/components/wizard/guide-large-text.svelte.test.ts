import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import {
  guide,
  PlanMap,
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
    // What only a screen reader says is one pixel large.
    if (node.parentElement!.getBoundingClientRect().width <= 1) continue;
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
      await document.fonts.ready;

      expect(brokenWords(target)).toEqual([]);
      for (const control of target.querySelectorAll("[role=checkbox], [data-choice-dot]")) {
        const box = control.getBoundingClientRect();
        const words = control.closest("label, [role=radio]")!.querySelector(".font-medium")!;
        expect(words.getBoundingClientRect().top).toBeGreaterThanOrEqual(box.bottom);
      }
    }
  );

  it("keeps the words of each button of the plan in the button at 200% text", async () => {
    root.style.fontSize = "200%";
    for (const [id, option] of [
      ["start", "new"],
      ["glucose", "dexcom-g7"],
      ["insulin", "pump"],
      ["pump", "tslim-x2"],
      ["runner", "Control-IQ"],
      ["more", "gluroo"],
      ["hosting", "hosted"],
    ]) {
      guide.answer(id, [option]);
    }
    guide.done = ["gluroo/enter-account", "gluroo/turn-on-connector"];
    // SetupGuide.svelte lets the words of each button wrap.
    const within = document.createElement("div");
    within.className = ["h-auto", "max-w-full", "py-2", "whitespace-normal"]
      .map((rule) => `@max-[18rem]:[&_[data-slot=button]]:${rule}`)
      .join(" ");
    target.append(within);
    await render(PlanMap, { target: within });
    await expect.poll(() => target.querySelector("[data-still-on]")).not.toBeNull();
    await document.fonts.ready;

    const card = target.querySelector("[data-still-on]")!;
    for (const button of card.querySelectorAll("button, a")) {
      const words = document.createRange();
      words.selectNodeContents(button);
      const [inside, outside] = [words.getBoundingClientRect(), button.getBoundingClientRect()];
      expect(inside.left).toBeGreaterThanOrEqual(outside.left);
      expect(inside.right).toBeLessThanOrEqual(outside.right);
    }
  });

  it("breaks no name in the picture of the setup at 200% text", async () => {
    root.style.fontSize = "200%";
    guide.answer("more", ["myfitnesspal"]);
    await render(SetupPicture, { target, props: {} });
    await expect.element(page.getByText("MyFitnessPal")).toBeVisible();
    await document.fonts.ready;
    expect(brokenWords(target)).toEqual([]);
  });

  it.each([100, 125, 150, 175, 200])(
    "keeps the name of the site off the menu button at %i% text",
    async (size) => {
      root.style.fontSize = `${size}%`;
      // The header has the whole width.
      target.className = "";
      await render(SiteHeader, { target, props: {} });
      await document.fonts.ready;
      const link = target.querySelector("a")!;
      const menu = page.getByRole("button", { name: "Toggle menu" }).element();
      const name = link.querySelector("span")!;
      const end = Math.max(link.getBoundingClientRect().right, name.getBoundingClientRect().right);
      expect(end).toBeLessThan(menu.getBoundingClientRect().left);
      expect(menu.getBoundingClientRect().right).toBeLessThanOrEqual(width);
      // The logo says it too, so the link always has a name.
      expect(link.querySelector("img")!.alt).toBe("Nocturne");
      // It goes only when it has no room.
      const shows = width === 390 ? 150 : 125;
      if (size <= shows) expect(name.getBoundingClientRect().width).toBeGreaterThan(0);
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

it.each([700, 768, 1280])(
  "breaks no word of the answers at 200%% text, %i pixels",
  async (width) => {
    await page.viewport(width, 800);
    root.style.fontSize = "200%";
    const target = guideRoot();
    guide.clear();
    try {
      for (const id of ["glucose", "more"]) {
        const screen = await render(QuestionScreen, { target, props: { id } });
        await document.fonts.ready;
        expect(brokenWords(target), id).toEqual([]);
        await screen.unmount();
      }
      // At the normal size, there are two in a row.
      root.style.fontSize = "";
      await render(QuestionScreen, { target, props: { id: "more" } });
      const [first, second] = target.querySelectorAll("label");
      expect(second.getBoundingClientRect().top).toBe(first.getBoundingClientRect().top);
    } finally {
      root.style.fontSize = "";
      target.remove();
      guide.clear();
    }
  }
);
