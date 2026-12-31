import { flushSync, tick } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { close, control, press, show as showScreen } from "#lib/test-stubs/guide-screen.js";
import { guide } from "./guide.svelte.js";
import QuestionScreen from "./QuestionScreen.svelte";
import type { QuestionId } from "./types.js";

// Shows the mode that each artwork asks the library for.
vi.mock("water-ui", async (importOriginal) => ({
  ...(await importOriginal<typeof import("water-ui")>()),
  Artwork: (await import("../../../../../../app/src/lib/test-stubs/Artwork.test-stub.svelte"))
    .default,
}));

const show = (id: QuestionId) => showScreen(QuestionScreen, { id });
const fills = (within: ParentNode = document) => [
  ...within.querySelectorAll("[data-choice-wash] [data-testid=artwork]"),
];
/** The element with the text of a card, which sets the color of the small text. */
const isStrong = (card: Element) =>
  card.querySelector(".text-muted-foreground")!.closest("[class*='--muted-foreground:']") !== null;

function saveData(on: boolean) {
  Object.defineProperty(navigator, "connection", { value: { saveData: on }, configurable: true });
}

beforeEach(() => {
  guide.clear();
  guide.answer("places", ["phone", "bed", "computer", "home"]);
});
afterEach(() => {
  close();
  Reflect.deleteProperty(navigator, "connection");
});

describe("the fill of a card", () => {
  it("is on each selected checkbox card, below its text, and on no other", async () => {
    show("people");
    expect(fills()).toEqual([]);

    await press("Family or friends");
    await press("A care team");
    const filled = [control("Family or friends")!, control("A care team")!];
    for (const card of document.querySelectorAll("label")) {
      expect(fills(card)).toHaveLength(filled.includes(card) ? 1 : 0);
    }
    for (const card of filled) {
      expect(card.firstElementChild!.matches("[data-choice-wash]")).toBe(true);
      expect(card.className.split(" ")).toEqual(
        expect.arrayContaining(["relative", "isolate", "overflow-hidden"])
      );
      // Without a position, the text is under the fill, although it comes after it.
      const text = card.querySelector("[data-choice-wash] + *")!;
      expect(text.textContent).toContain(card.textContent.trim().slice(0, 5));
      expect(text.classList.contains("relative")).toBe(true);
    }
    expect(fills()).toHaveLength(2);

    await press("A care team");
    expect(fills(control("A care team"))).toEqual([]);
  });

  it("goes with small text in the foreground color, on both kinds of card", async () => {
    const answers: [QuestionId, string, string][] = [
      ["displays", first("displays"), second("displays")],
      ["start", first("start"), second("start")],
    ];
    for (const [id, chosen, other] of answers) {
      show(id);
      await press(chosen);
      expect(isStrong(control(chosen)!), chosen).toBe(true);
      expect(isStrong(control(other)!), other).toBe(false);
    }
  });

  it("is the fixed picture on every card of a screen", async () => {
    show("displays");
    const cards = [...document.querySelectorAll("label")];
    for (const card of cards) {
      if (fills(card).length > 0) continue;
      card.click();
      flushSync();
      await tick();
    }
    expect(fills().length).toBeGreaterThan(5);
    expect(new Set(fills().map((fill) => fill.getAttribute("data-mode")))).toEqual(
      new Set(["static"])
    );

    show("start");
    await press(first("start"));
    expect(fills().map((fill) => fill.getAttribute("data-mode"))).toEqual(["static"]);
  });

  it("is not there when the browser asks to save data, also on an old answer", async () => {
    saveData(true);
    show("people");
    await press("Family or friends");
    expect(guide.answers.people).toEqual(["family"]);
    expect(fills()).toEqual([]);

    show("people");
    expect(fills()).toEqual([]);
    show("start");
    await press(first("start"));
    expect(fills()).toEqual([]);
  });
});

const titled = (id: QuestionId) =>
  guide.question(id).options.filter((option) => option.description || option.facts?.length);
const first = (id: QuestionId) => titled(id)[0].title;
const second = (id: QuestionId) => titled(id)[1].title;
