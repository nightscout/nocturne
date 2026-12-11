import { describe, expect, it } from "vitest";
import { cardPassage } from "./public-text.svelte.js";

describe("cardPassage", () => {
  it("reads the lead and the figures in the order the card sets them, each as a sentence", () => {
    expect(
      cardPassage({
        lead: "Your sensor kept count all year.",
        marks: [],
        figures: [{ value: "98,765", label: "glucose readings" }],
        figureFirst: false,
      })
    ).toBe("Your sensor kept count all year. 98,765 glucose readings.");
    expect(
      cardPassage({
        lead: "in range",
        marks: [],
        figures: [{ value: "82", unit: "%", over: "On average" }],
        figureFirst: true,
      })
    ).toBe("On average 82 %. in range.");
  });

  it("names a card it has no words for", () => {
    expect(cardPassage(null)).toBe("A card from a year in review.");
  });
});
