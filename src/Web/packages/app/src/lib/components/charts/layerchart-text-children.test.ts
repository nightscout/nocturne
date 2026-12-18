import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { sourceFiles } from "../../test-utils/source-files";
import { svelteElements } from "../../test-utils/source-parse";

/**
 * layerchart 2.x's <Text> renders its `value` prop and has no children snippet, so `<Text
 * ...>{expr}</Text>` silently paints nothing. Labels must pass `value` or drop to a native <text>
 * element.
 */

const roots = [
  fileURLToPath(new URL("../../../../src", import.meta.url)),
  fileURLToPath(new URL("../../../../node_modules/@nocturne/charts/src", import.meta.url)),
];

/** Elements named `Text` in the template, not text in a comment, a string or a script. */
function textUsages(source: string): { withChildren: number; total: number } {
  const usages = svelteElements(source, "Text");
  return {
    withChildren: usages.filter((usage) => usage.hasChildren).length,
    total: usages.length,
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

describe("textUsages", () => {
  it("counts a <Text> with children as one", () => {
    expect(textUsages(`<Text value="a" /><Text x={1}>{label}</Text>`)).toEqual({
      withChildren: 1,
      total: 2,
    });
  });

  it("finds <Text> in a block and nested in another element", () => {
    expect(textUsages(`{#if a}<g><Text>{label}</Text></g>{/if}`)).toEqual({
      withChildren: 1,
      total: 1,
    });
  });

  it("does not count <Text> written in a comment, a string or a script, nor other names", () => {
    const source = `<script>const a = "<Text>x</Text>";</script>
<!-- <Text>x</Text> -->
<p title="<Text>x</Text>">&lt;Text&gt;</p><TextField>x</TextField><text>y</text>`;

    expect(textUsages(source)).toEqual({ withChildren: 0, total: 0 });
  });
});
