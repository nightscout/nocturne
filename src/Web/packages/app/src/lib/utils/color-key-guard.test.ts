import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { packageSourceFiles } from "#lib/test-utils/source-files.js";
import { svelteElements } from "#lib/test-utils/source-parse.js";
import { TREE_SCAN_TIMEOUT_MS } from "#lib/test-utils/tree-scan.js";

const SIZE = String.raw`(?:0\.5|[1-5](?:\.5)?)(?![\d.])`;
const SMALL = new RegExp(
  String.raw`\bsize-${SIZE}|\bh-${SIZE}[^"]*\bw-${SIZE}|\bw-${SIZE}[^"]*\bh-${SIZE}`
);
const DATA_COLOR =
  /\bbg-\((?:--|image:--)|\bbg-(?:glucose|insulin|iob|basal|bolus|carbs|pump-mode|chart|severity|status|lane)\b|style="background/;

/**
 * Whether `tag`, an element that holds nothing, is a small mark in a color of the data without the
 * `color-key` of theme.css, so that forced colors leave it empty.
 */
const losesItsColor = (tag: string) =>
  /^<(?:span|div|i)\b/.test(tag) &&
  SMALL.test(tag) &&
  DATA_COLOR.test(tag) &&
  !/\babsolute\b/.test(tag) &&
  !/\bcolor-key\b/.test(tag);

const packages = fileURLToPath(new URL("../../../../", import.meta.url));

describe("a small mark in a color of the data", () => {
  it("keeps its color with forced colors", { timeout: TREE_SCAN_TIMEOUT_MS }, () => {
    const files = packageSourceFiles(packages, { extensions: [".svelte"] });
    const marks = files.flatMap((file) => {
      const text = readFileSync(file, "utf8");
      return DATA_COLOR.test(text)
        ? ["span", "div", "i"]
            .flatMap((name) => svelteElements(text, name))
            .filter((element) => !element.hasChildren)
            .map(({ start, end }) => ({ file, tag: text.slice(start, end) }))
        : [];
    });

    expect(marks.filter(({ tag }) => /\bcolor-key\b/.test(tag)).length).toBeGreaterThan(50);
    expect(
      marks
        .filter(({ tag }) => losesItsColor(tag))
        .map(({ file, tag }) => `${relative(packages, file).replaceAll("\\", "/")}: ${tag}`)
    ).toEqual([]);
  });

  it("is told from its tag", () => {
    for (const lost of [
      `<span class="size-2 rounded-full bg-(--dot)"></span>`,
      `<div class="h-3 w-3 rounded bg-glucose-high"></div>`,
      `<span class="inline-block h-0.5 w-3 bg-(--swatch)"></span>`,
      `<div class="h-4 w-4 rounded-full" style="background: #00ff00"></div>`,
      `<span class="size-3 bg-(image:--hatch)"></span>`,
    ])
      expect(losesItsColor(lost), lost).toBe(true);
    for (const kept of [
      `<span class="size-2 rounded-full bg-(--dot) color-key"></span>`,
      `<span class="size-2 rounded-full bg-foreground"></span>`,
      `<span class="h-full w-(--share) bg-(--band)"></span>`,
      `<svg class="size-3 bg-(--swatch)"></svg>`,
    ])
      expect(losesItsColor(kept), kept).toBe(false);
  });
});
