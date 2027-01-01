import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { packageSourceFiles } from "#lib/test-utils/source-files.js";
import { TREE_SCAN_TIMEOUT_MS } from "#lib/test-utils/tree-scan.js";

/**
 * Forced colors (Windows high contrast) remove every shadow, and a focus ring is one. A control
 * with such a ring that also takes the browser's outline away shows no focus there, and neither
 * does a box whose ring stands for a control that is not painted. `outline-hidden` is an outline
 * with forced colors only, so it takes the variant of the ring: without one, every control has the
 * outline there, in focus or not.
 *
 * This reads one string at a time. `forced-colors.svelte.test.ts` measures the shared controls.
 */
function unseenFocus(classes: string): boolean {
  const names = classes.split(/\s+/);
  if (names.includes("outline-hidden")) return true;
  if (names.some((name) => /(?:^|:)focus(?:-visible)?:outline-none$/.test(name))) return true;
  return names.some((name) => {
    const ring = name.match(
      /^((?:\S+:)?(has-focus|focus-within|focus(?:-visible)?):(?:\S+:)?)ring-\[?[1-9]/
    );
    if (!ring || names.includes(`${ring[1]}outline-hidden`)) return false;
    return names.includes("outline-none") || /^(?:has-focus|focus-within)$/.test(ring[2]!);
  });
}

const LITERAL = /"[^"]*"|`[^`]*`|'[^'\n]*'/g;
const packages = fileURLToPath(new URL("../../../../", import.meta.url));

describe("the focus of a control with forced colors", () => {
  it(
    "has an outline of the same variant beside a ring that replaces the browser's",
    { timeout: TREE_SCAN_TIMEOUT_MS },
    () => {
      const files = packageSourceFiles(packages, { extensions: [".svelte", ".ts"] }).filter(
        (file) => file !== fileURLToPath(import.meta.url)
      );
      const found = files.flatMap((file) =>
        (readFileSync(file, "utf8").match(LITERAL) ?? [])
          .filter((literal) => unseenFocus(literal.slice(1, -1)))
          .map((literal) => `${relative(packages, file).replaceAll("\\", "/")}: ${literal}`)
      );

      expect(files.length).toBeGreaterThan(100);
      expect(found).toEqual([]);
    }
  );

  it("is told from the classes", () => {
    for (const unseen of [
      "outline-none focus-visible:ring-3",
      "focus:outline-none focus:ring-2 focus:ring-ring",
      "outline-none focus-visible:ring-[3px]",
      "outline-none focus-visible:after:ring-2",
      "outline-hidden focus-visible:ring-2",
      "focus-visible:outline-none focus:outline-hidden focus-visible:ring-2",
      "focus-visible:bg-accent focus-visible:outline-none",
      "has-focus:ring-[3px]",
      "focus-within:ring-4",
    ])
      expect(unseenFocus(unseen), unseen).toBe(true);
    for (const seen of [
      "focus-visible:outline-hidden focus-visible:ring-3",
      "outline-none focus-visible:after:outline-hidden focus-visible:after:ring-2",
      "focus-visible:ring-3",
      "focus-within:outline-hidden focus-within:ring-4",
      "outline-none",
      "outline-none focus-visible:ring-0",
    ])
      expect(unseenFocus(seen), seen).toBe(false);
  });
});
