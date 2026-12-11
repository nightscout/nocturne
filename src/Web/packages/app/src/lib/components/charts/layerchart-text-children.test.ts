import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { sourceFiles } from "../../test-utils/source-files";

/**
 * layerchart 2.x's <Text> renders its `value` prop and has no children snippet, so `<Text
 * ...>{expr}</Text>` silently paints nothing. Labels must pass `value` or drop to a native <text>
 * element.
 */

const roots = [
  fileURLToPath(new URL("../../../../src", import.meta.url)),
  fileURLToPath(new URL("../../../../node_modules/@nocturne/charts/src", import.meta.url)),
];

/** A closing tag is the tell: only a children block needs one. */
function textUsages(source: string): { withChildren: number; total: number } {
  return {
    withChildren: source.match(/<\/Text>/g)?.length ?? 0,
    total: source.match(/<Text\b/g)?.length ?? 0,
  };
}

const scanned = roots
  .flatMap((root) =>
    sourceFiles(root, { extensions: [".svelte"] }).map((file) => ({
      id: relative(root, file).replaceAll("\\", "/"),
      ...textUsages(readFileSync(file, "utf8")),
    }))
  )
  .filter((f) => f.total > 0);

describe("layerchart <Text> usage", () => {
  it("scans a non-empty set of <Text> call sites", () => {
    // A guard that discovers nothing passes vacuously.
    expect(scanned.length).toBeGreaterThan(0);
    expect(scanned.reduce((n, f) => n + f.total, 0)).toBeGreaterThan(0);
  });

  it("never gives <Text> snippet children", () => {
    const offenders = scanned.filter((f) => f.withChildren > 0).map((f) => f.id);

    expect(offenders).toEqual([]);
  });
});
