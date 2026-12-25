import { afterEach, describe, expect, it } from "vitest";
import { hostSurface } from "water-ui";

const root = document.documentElement;
const original = { className: root.className, style: root.getAttribute("style") };

afterEach(() => {
  root.className = original.className;
  if (original.style === null) root.removeAttribute("style");
  else root.setAttribute("style", original.style);
});

describe("the surface watercolour artwork reads beside a stored light scheme", () => {
  it.each([
    ["nightscout-theme", "dark"],
    ["trio-theme", "light"],
  ])("answers for the %s class the %s surface", (className, surface) => {
    root.className = className;
    root.setAttribute("style", "color-scheme: light");

    expect(hostSurface()).toBe(surface);
  });
});
