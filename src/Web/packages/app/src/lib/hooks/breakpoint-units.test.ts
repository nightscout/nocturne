import { readdirSync, readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

const SOURCE = new URL("../../", import.meta.url);

/** Tailwind's sm to 2xl, in px at a default font of 16 px, and the width just below each. */
const BREAKPOINTS = [640, 768, 1024, 1280, 1536].flatMap((px) => [
  `${px}`,
  `${px - 1}`,
  `${px - 1}\\.\\d+`,
]);
const WIDTH = `width\\s*(?::|[<>]=?)\\s*(?:${BREAKPOINTS.join("|")})px`;
const QUERY = new RegExp(`@media[^{]*${WIDTH}|(?:MediaQuery|matchMedia|super)\\([^;]*${WIDTH}`);

/**
 * Tailwind's breakpoints are in rem, which in a media query is the default font size of the
 * browser. The same width in px parts from them for a person who set another size, and then half of
 * the page has the layout of a phone.
 */
describe("a query of the window's width", () => {
  const files = readdirSync(SOURCE, { recursive: true, encoding: "utf8" }).filter(
    (file) => /\.(svelte|ts|css)$/.test(file) && !/\.test\.(ts|svelte)$/.test(file)
  );

  it("is found in px", () => {
    for (const query of [
      "@media (min-width: 768px) {",
      "@media print and (max-width: 767.98px) {",
      "@media (width < 1024px) {",
      'new MediaQuery("max-width: 639px")',
      'super("max-width: 767.98px")',
      'window.matchMedia("(min-width: 1280px)")',
    ])
      expect(query).toMatch(QUERY);
    expect("@container (min-width: 768px) {").not.toMatch(QUERY);
    expect("@media (width >= 48rem) {").not.toMatch(QUERY);
  });

  it("gives a breakpoint of Tailwind in rem", () => {
    expect(files).toContain("lib/hooks/is-mobile.svelte.ts");
    expect(files.filter((file) => QUERY.test(readFileSync(new URL(file, SOURCE), "utf8")))).toEqual(
      []
    );
  });
});
