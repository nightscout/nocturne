import { describe, expect, it, vi } from "vitest";
import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
import { cardText } from "./card-text.svelte.js";

// Numbers are formatted in the viewer's locale; the expectations here are written in en-US.
vi.mock("#lib/stores/appearance-store.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/stores/appearance-store.svelte.js")>()),
  regionFormat: { current: "en-US" },
  preferredLanguage: { current: "en" },
}));

const K = WrappedSlideKind;
const story: WrappedStory = { year: 2026, days: [], dots: [], slides: [] };
const cardOf = (slide: Partial<WrappedSlide>) => cardText(slide as WrappedSlide, story)!;

describe("cardText", () => {
  it.each([
    [1, "change your loop made, so you did not have to."],
    [1234, "changes your loop made, so you did not have to."],
  ])("sets %i loop changes above the rest of their sentence", (changes, lead) => {
    const card = cardOf({ kind: K.Loop, loop: { changes } });
    expect(card).toMatchObject({ lead, figures: [{ value: changes.toLocaleString("en-US") }] });
  });

  it.each([
    [1, "time your sensor probably read low from pressure at night."],
    [8, "times your sensor probably read low from pressure at night."],
  ])("sets %i compression lows above the rest of their sentence", (count, lead) => {
    const card = cardOf({ kind: K.Compression, compression: { count } });
    expect(card).toMatchObject({ lead, figures: [{ value: String(count) }] });
  });

  it.each([
    [1, "meal you counted"],
    [2345, "meals you counted"],
  ])("labels %i counted meals", (meals, label) => {
    const card = cardOf({ kind: K.Decisions, decisions: { doses: 900, meals } });
    expect(card.figures[1]).toEqual({ value: meals.toLocaleString("en-US"), label });
  });

  it.each([
    [1, "1 unit"],
    [2.55, "2.55 units"],
  ])("marks a signature dose of %d in its lead", (units, marked) => {
    const card = cardOf({ kind: K.SignatureBolus, signatureBolus: { units } });
    expect(card).toMatchObject({
      lead: `Your signature dose was ${marked}.`,
      marks: [marked],
    });
  });
});
