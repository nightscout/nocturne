import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { packageSourceFiles } from "#lib/test-utils/source-files.js";
import { TREE_SCAN_TIMEOUT_MS } from "#lib/test-utils/tree-scan.js";

/**
 * Forced colors (Windows high contrast) remove every shadow, and a focus ring is one. A control
 * with such a ring that also takes the browser's outline away shows no focus there.
 * `outline-hidden` is an outline with forced colors only, so it takes the variant of the ring:
 * without one, every control has the outline there, in focus or not.
 */
function unseenFocus(classes: string): boolean {
  const names = classes.split(/\s+/);
  if (names.includes("outline-hidden")) return true;
  const removes = names.some((name) => /(?:^|:)outline-none$/.test(name));
  const rings = names.flatMap(
    (name) => name.match(/^((?:\S+:)?focus(?:-visible)?:(?:\S+:)?)ring-\[?[1-9]/)?.[1] ?? []
  );
  return removes && rings.some((variant) => !names.includes(`${variant}outline-hidden`));
}

const LITERAL = /"[^"]*"|`[^`]*`|'[^'\n]*'/g;
const packages = fileURLToPath(new URL("../../../../", import.meta.url));

describe("the focus of a control with forced colors", () => {
  it("has an outline wherever the focus is a ring", { timeout: TREE_SCAN_TIMEOUT_MS }, () => {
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
  });

  it("is told from the classes", () => {
    for (const unseen of [
      "outline-none focus-visible:ring-3",
      "focus:outline-none focus:ring-2 focus:ring-ring",
      "outline-none focus-visible:ring-[3px]",
      "outline-none focus-visible:after:ring-2",
      "outline-hidden focus-visible:ring-2",
      "focus-visible:outline-none focus:outline-hidden focus-visible:ring-2",
    ])
      expect(unseenFocus(unseen), unseen).toBe(true);
    for (const seen of [
      "focus-visible:outline-hidden focus-visible:ring-3",
      "outline-none focus-visible:after:outline-hidden focus-visible:after:ring-2",
      "focus-visible:ring-3",
      "outline-none",
      "outline-none focus-visible:ring-0",
    ])
      expect(unseenFocus(seen), seen).toBe(false);
  });
});
