import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { PAGE_MARGIN_MM, paperContentWidthMm } from "./paper";

describe("paper", () => {
  it("keeps the @page margin in app.css equal to PAGE_MARGIN_MM", () => {
    const css = readFileSync(new URL("../../../../app.css", import.meta.url), "utf8");
    const margin = /@page\s*\{[^}]*margin:\s*([\d.]+)cm/.exec(css);

    expect(margin, "app.css sets the @page margin in centimetres").not.toBeNull();
    expect(Number(margin![1]) * 10).toBeCloseTo(PAGE_MARGIN_MM);
  });

  it("turns the page a landscape report names, and no other", () => {
    const css = readFileSync(new URL("../../../../app.css", import.meta.url), "utf8");
    const sizes = [...css.matchAll(/@page([^{]*)\{([^}]*)\}/g)].map(([, name, rules]) => [
      name.trim(),
      /size:\s*([^;]+);/.exec(rules)?.[1],
    ]);

    expect(sizes).toEqual([
      ["", undefined],
      ["report-landscape", "landscape"],
    ]);
  });

  it("fits A4 and Letter, upright and sideways", () => {
    // A4 is the narrower sheet upright, Letter sideways.
    expect(paperContentWidthMm("portrait")).toBeCloseTo(210 - 24);
    expect(paperContentWidthMm("landscape")).toBeCloseTo(279.4 - 24);
  });
});
