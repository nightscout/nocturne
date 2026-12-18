import { describe, expect, it } from "vitest";
import { collapsed, words } from "./words";

describe("words", () => {
  it("matches the words across any whitespace between them", () => {
    expect(words("only the last 24 hours").test("only the\n   last 24\thours")).toBe(true);
  });

  it("does not match when a word differs", () => {
    expect(words("only the last 24 hours").test("only the last 12 hours")).toBe(false);
  });

  it("takes punctuation literally", () => {
    expect(words("3.9 and 10.0 mmol/L").test("3x9 and 10.0 mmol/L")).toBe(false);
    expect(words("3.9 and 10.0 mmol/L").test("3.9 and\n10.0 mmol/L")).toBe(true);
  });

  it("passes flags on", () => {
    expect(words("Seen", "i").test("seen")).toBe(true);
  });
});

describe("collapsed", () => {
  it("joins lines and runs of spaces into single spaces", () => {
    expect(collapsed("\n  Only members\n   can manage ")).toBe("Only members can manage");
  });
});
