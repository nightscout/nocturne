import { drawnPicture } from "#lib/test-stubs/drawn-pictures.js";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it } from "vitest";
import { guide, QuestionScreen } from "@nocturne/web-test-sources/guide-question";
import GlucoseTileWashHarness from "#lib/components/dashboard/GlucoseTileWashHarness.test.svelte";
import { illustrations } from "#lib/stores/illustrations.svelte.js";

/*
 * With the real library: a palette that it does not ship falls back to another one without an error.
 */

const root = document.documentElement;
const surfaces = [
  { surface: "light", water: "wash/water" },
  { surface: "dark", water: "wash/water_dark" },
];

describe("the picture of the wash", () => {
  let classes: string;
  beforeEach(() => {
    classes = root.className;
    guide.clear();
  });
  afterEach(() => {
    root.className = classes;
    illustrations.current = "animated";
    guide.clear();
  });

  it.each(surfaces)("is water on a selected card of the guide, $surface", async (each) => {
    root.classList.remove("light", "dark");
    root.classList.add(each.surface);
    for (const [id, role] of [
      ["people", "checkbox"],
      ["start", "radio"],
    ] as const) {
      const screen = await render(QuestionScreen, { id });
      await page.getByRole(role).first().click();
      await expect
        .poll(() => drawnPicture(document.querySelector("[data-choice-wash]")), { message: role })
        .toBe(each.water);
      await screen.unmount();
    }
  });

  it.each(surfaces)(
    "stays slate on the glucose tile, which asks for it, $surface",
    async (each) => {
      root.classList.remove("light", "dark");
      root.classList.add(each.surface);
      illustrations.current = "still";
      await render(GlucoseTileWashHarness, { mills: 1_700_000_000_000, variant: "in-range" });

      // The tile paints for a light surface in every theme.
      await expect
        .poll(() => drawnPicture(document.querySelector(".wash-grain")))
        .toBe("wash/slate");
    }
  );
});
