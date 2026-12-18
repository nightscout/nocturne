import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";
import { PAGE_MARGIN_MM } from "./paper";

describe("paper", () => {
  it("keeps the @page margin in app.css equal to PAGE_MARGIN_MM", () => {
    const css = readFileSync(new URL("../../../../app.css", import.meta.url), "utf8");
    const margin = /@page\s*\{[^}]*margin:\s*([\d.]+)cm/.exec(css);

    expect(margin, "app.css sets the @page margin in centimetres").not.toBeNull();
    expect(Number(margin![1]) * 10).toBeCloseTo(PAGE_MARGIN_MM);
  });
});
