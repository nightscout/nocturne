import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it } from "vitest";
import { emulateTouch } from "#lib/test-stubs/touch-device.js";
import TouchSizeHarness from "./TouchSizeHarness.test.svelte";

/** Height with a mouse, and height with a finger. */
const HEIGHTS: Record<string, [mouse: number, finger: number]> = {
  "button default": [36, 44],
  "button sm": [32, 44],
  "button lg": [40, 44],
  "button cta": [40, 44],
  "button icon": [36, 44],
  "button icon-sm": [32, 44],
  "button xs": [28, 28],
  "button icon-xs": [28, 28],
  "button icon-2xs": [20, 20],
  "input default": [36, 44],
  "input sm": [32, 44],
  "input heading": [40, 44],
  "input page-title": [40, 44],
  "input xs": [28, 28],
  "select default": [36, 44],
  "select sm": [32, 44],
  "select xs": [28, 28],
  "toggle default": [36, 44],
  "toggle sm": [32, 44],
  "toggle lg": [40, 44],
  "toggle xs": [28, 28],
  "toggle icon-xs": [28, 28],
  "toggle-group-item sm": [32, 44],
  "input-group": [36, 44],
};

const box = (testId: string) =>
  page.getByTestId(testId, { exact: true }).element().getBoundingClientRect();

function heights() {
  return Object.fromEntries(Object.keys(HEIGHTS).map((id) => [id, box(id).height]));
}

const expected = (pointer: 0 | 1) =>
  Object.fromEntries(Object.entries(HEIGHTS).map(([id, h]) => [id, h[pointer]]));

describe("the size of controls", () => {
  const original = [window.innerWidth, window.innerHeight] as const;

  afterEach(async () => {
    await emulateTouch(false);
    await page.viewport(...original);
  });

  it.each([360, 1280])("does not grow with a mouse, %ipx wide", async (width) => {
    await page.viewport(width, 800);
    await render(TouchSizeHarness);

    expect(heights()).toEqual(expected(0));
  });

  it.each([360, 1280])("is 44px on a touch device, %ipx wide", async (width) => {
    await emulateTouch(true);
    await page.viewport(width, 800);
    await render(TouchSizeHarness);

    expect(heights()).toEqual(expected(1));
    for (const id of ["button default", "button sm", "button icon", "button icon-sm", "toggle sm"])
      expect(box(id).width, id).toBeGreaterThanOrEqual(44);
  });

  it("keeps a field in a line of text at the height of the text", async () => {
    await render(TouchSizeHarness);
    const mouse = box("input inline").height;
    await emulateTouch(true);

    expect(box("input inline").height).toBe(mouse);
  });

  it("makes the search field of a list 44px high on a touch device", async () => {
    await emulateTouch(true);
    await render(TouchSizeHarness);

    const field = page.getByTestId("command-input").element();
    expect(
      field.closest("[data-slot='command-input-wrapper']")!.getBoundingClientRect().height
    ).toBe(44);
  });
});
