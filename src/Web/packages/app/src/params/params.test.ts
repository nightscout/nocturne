import { describe, expect, it } from "vitest";
import { params } from "./index";

const accepts = (matcher: keyof typeof params, value: string) =>
  !(params[matcher]["~standard"].validate(value) as { issues?: unknown }).issues;

describe("the param matchers", () => {
  it("take a link token and nothing else", () => {
    expect(accepts("wrappedToken", "0123456789abcdef")).toBe(true);
    expect(accepts("wrappedToken", "0123456789abcdeu")).toBe(false);
    expect(accepts("wrappedToken", "0123456789abcde")).toBe(false);
  });

  it("take the two image files and nothing else", () => {
    expect(accepts("wrappedImage", "card.png")).toBe(true);
    expect(accepts("wrappedImage", "preview.png")).toBe(true);
    expect(accepts("wrappedImage", "toString")).toBe(false);
    expect(accepts("wrappedImage", "card.jpg")).toBe(false);
  });
});
