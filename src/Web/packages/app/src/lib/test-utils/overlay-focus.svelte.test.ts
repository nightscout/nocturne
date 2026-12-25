import { afterEach, expect, it } from "vitest";
import { page } from "vitest/browser";
import { overlayFocused } from "./overlay-focus.js";

afterEach(() => document.body.replaceChildren());

it("ends the opening animation of the overlay on top, so a press and its release hit one element", async () => {
  document.body.innerHTML = `
    <div role="dialog" data-state="open"></div>
    <div role="dialog" data-state="open"><button>Remove</button></div>`;
  const [below, top] = document.querySelectorAll('[role="dialog"]');
  const slide = [{ transform: "translateY(300px)" }, { transform: "none" }];
  const animations = [below, top].map((dialog) => dialog.animate(slide, 60_000));
  const button = page.getByRole("button", { name: "Remove" }).element();
  if (button instanceof HTMLElement) button.focus();

  await overlayFocused();

  expect(animations.map((animation) => animation.playState)).toEqual(["running", "finished"]);
});
