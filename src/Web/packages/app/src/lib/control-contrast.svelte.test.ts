import { render } from "vitest-browser-svelte";
import { afterEach, expect, it } from "vitest";
import { Button } from "#lib/components/ui/button/index.js";
import { Checkbox } from "#lib/components/ui/checkbox/index.js";
import ChoiceCard from "#lib/components/wizard/ChoiceCardHarness.test.svelte";
import { THEME_ROOT_CLASS } from "#lib/stores/appearance-store.svelte.js";

const root = document.documentElement;
const original = root.className;
afterEach(() => {
  root.className = original;
});

/** The luminance of a colour over a surface, read off a canvas. */
function luminance(...layers: string[]): number {
  const context = document.createElement("canvas").getContext("2d")!;
  for (const layer of layers) {
    context.fillStyle = layer;
    context.fillRect(0, 0, 1, 1);
  }
  const [r, g, b] = [...context.getImageData(0, 0, 1, 1).data].map((channel) => {
    const s = channel / 255;
    return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
}

function contrast(color: string, surface: string): number {
  const [light, dark] = [luminance(surface, color), luminance(surface)].sort((x, y) => y - x);
  return (light + 0.05) / (dark + 0.05);
}

const themes = Object.entries(THEME_ROOT_CLASS).flatMap(([theme, className]) =>
  ["light", "dark"].map((scheme) => ({
    name: `${theme}, ${scheme}`,
    classes: [className, scheme === "dark" && "dark"].filter(Boolean).join(" "),
  }))
);

it.each(themes)("an empty control and the focus ring reach 3:1: $name", async ({ classes }) => {
  root.className = classes;
  await render(Checkbox, {});
  await render(ChoiceCard);
  await render(Button, { "aria-label": "Save" });
  // A colour is on its way to its value for some frames after a change of the theme.
  root.append(
    Object.assign(document.createElement("style"), {
      textContent: "* { transition: none !important }",
    })
  );

  const style = (selector: string) => getComputedStyle(document.querySelector(selector)!);
  const button = document.querySelector<HTMLElement>("button[aria-label=Save]")!;
  button.focus({ focusVisible: true } as FocusOptions);
  const colors = {
    checkbox: style("[data-slot=checkbox]").borderTopColor,
    radio: style("[aria-checked=false] [data-choice-dot]").borderTopColor,
    ring: getComputedStyle(button).getPropertyValue("--tw-ring-color"),
  };
  for (const surface of ["--background", "--card"]) {
    const behind = getComputedStyle(root).getPropertyValue(surface);
    for (const [control, color] of Object.entries(colors)) {
      expect(contrast(color, behind), `${control} on ${surface}`).toBeGreaterThanOrEqual(3);
    }
  }
});
