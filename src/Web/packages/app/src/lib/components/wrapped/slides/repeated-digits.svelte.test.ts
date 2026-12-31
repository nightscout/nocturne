import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { WrappedSlideKind, WrappedUnit, type WrappedStory } from "@nocturne/api-client";
import SlideOnScreen from "./SlideOnScreen.test.svelte";

const story = (unit: WrappedUnit): WrappedStory => ({
  year: 2026,
  unit,
  hour12: true,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: [{ day: 0, date: "2026-01-01", tirPercent: 50, full: true, coverage: 1 }],
  dots: [{ day: 0, minute: 90, mgdl: 120 }],
  slides: [],
});

const shown = (unit: WrappedUnit, values: number[], labels: number[], from: number, to: number) => {
  const step = unit === WrappedUnit.Mmol ? 0.1 : 1;
  return render(SlideOnScreen, {
    entry: {
      type: "slide",
      chapter: "Odd",
      seconds: 7,
      slide: {
        kind: WrappedSlideKind.RepeatedDigits,
        repeatedDigits: {
          values,
          labels,
          times: 900,
          histogramFrom: from,
          histogramStep: step,
          counts: Array.from({ length: Math.round((to - from) / step) + 1 }, () => 9),
        },
      },
    },
    story: story(unit),
    width: 324,
  });
};

const labels = () => [...document.querySelectorAll(".lit-label")];

describe("the repeated digits slide", () => {
  it("labels every value its mmol/L headline names, and says what the pink part is", async () => {
    const values = [2.2, 3.3, 4.4, 5.5, 6.6, 7.7, 8.8, 9.9];
    await shown(WrappedUnit.Mmol, values, [5.5, 6.6, 7.7, 8.8, 9.9], 2.2, 11);

    expect(labels().map((el) => Number(el.textContent))).toEqual(values);
    await expect
      .element(page.getByText("The pink part is the readings with a double digit, such as 5.5."))
      .toBeInTheDocument();
  });

  it.each([
    [WrappedUnit.Mgdl, [202, 212], "The pink part is the readings that are the same both ways."],
    [WrappedUnit.Mmol, [11.1], "The pink part is the readings with a double digit."],
  ])("gives no example in %s when the chart holds none of the values", async (unit, off, text) => {
    const [from, to] = unit === WrappedUnit.Mmol ? [3, 11] : [54, 200];
    await shown(unit, off, off, from!, to!);
    expect(labels()).toHaveLength(0);
    await expect.element(page.getByText(text)).toBeInTheDocument();
  });

  it("labels the most shown values in mg/dL, and none runs into another", async () => {
    const most = [99, 111, 121, 131, 141];
    await shown(WrappedUnit.Mgdl, [88, ...most, 151], most, 54, 200);

    expect(labels().map((el) => Number(el.textContent))).toEqual(most);
    const boxes = labels().map((el) => el.getBoundingClientRect());
    boxes.forEach((a, i) =>
      boxes.slice(i + 1).forEach((b) => {
        // A row up by at least the size of its letters is clear of the row under it.
        const apart = a.right <= b.left || b.right <= a.left || Math.abs(a.y - b.y) >= 12;
        expect(apart).toBe(true);
      })
    );
    await expect
      .element(page.getByText("the readings that are the same both ways, such as 99 and 111."))
      .toBeInTheDocument();
  });
});
