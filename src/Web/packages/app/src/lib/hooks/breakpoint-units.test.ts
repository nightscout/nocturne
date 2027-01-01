import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { sourceFiles } from "#lib/test-utils/source-files.js";
import { TREE_SCAN_TIMEOUT_MS } from "#lib/test-utils/tree-scan.js";

const SOURCE = fileURLToPath(new URL("../../", import.meta.url));

/** Tailwind's sm to 2xl, in px at a default font of 16 px, and the width just below each. */
const BREAKPOINTS = [640, 768, 1024, 1280, 1536].flatMap((px) => [
  `${px}`,
  `${px - 1}`,
  `${px - 1}\\.\\d+`,
]);
/** One of them, or a width that the script calculates. */
const WIDTH = `width\\s*(?::|[<>]=?)\\s*(?:${BREAKPOINTS.join("|")}|\\$\\{[^}]*\\})px`;
const QUERY = new RegExp(`@media[^{]*${WIDTH}|(?:MediaQuery|matchMedia|super)\\([^;]*${WIDTH}`);

/** The reason is at `IsMobile`. */
describe("a query of the window's width", () => {
  it("is found in px", () => {
    for (const query of [
      "@media (min-width: 768px) {",
      "@media print and (max-width: 767.98px) {",
      "@media (width < 1024px) {",
      'new MediaQuery("max-width: 639px")',
      "super(`max-width: ${MOBILE_BREAKPOINT - 0.02}px`)",
      'window.matchMedia("(min-width: 1280px)")',
    ])
      expect(query).toMatch(QUERY);
    expect("@container (min-width: 768px) {").not.toMatch(QUERY);
    expect("@media (width >= 48rem) {").not.toMatch(QUERY);
  });

  it(
    "gives a breakpoint of Tailwind in rem",
    () => {
      const files = sourceFiles(SOURCE, { extensions: [".svelte", ".ts", ".css"] }).filter(
        (file) => !/\.test\.(ts|svelte)$/.test(file)
      );
      const found = files.filter((file) => QUERY.test(readFileSync(file, "utf8")));

      expect(files.length).toBeGreaterThan(0);
      expect(found.map((file) => relative(SOURCE, file))).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );
});
