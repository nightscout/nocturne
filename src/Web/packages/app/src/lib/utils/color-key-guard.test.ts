import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { packageSourceFiles } from "#lib/test-utils/source-files.js";
import { svelteElements } from "#lib/test-utils/source-parse.js";
import { TREE_SCAN_TIMEOUT_MS } from "#lib/test-utils/tree-scan.js";

const SIZE = String.raw`(?:0|0\.5|[1-5](?:\.5)?)(?![\d.])`;
const SMALL = new RegExp(
  String.raw`\bsize-${SIZE}|\bh-${SIZE}[^"]*\bw-${SIZE}|\bw-${SIZE}[^"]*\bh-${SIZE}`
);
const DATA_COLOR =
  /\b(?:bg|border-b)-(?:\((?:--|image:--)|(?:glucose|insulin|iob|basal|bolus|carbs|pump-mode|chart|severity|status|lane|success|info|warning|(?:muted-)?foreground)\b)|style="background/;
/** A bar or a mark whose length or place is a value of the data. */
const BAR = /\b(?:w|left)-\(--|\bw-\[calc\([^\]]*var\(--/;
/** A color that the tag does not spell: from an expression, or from a style of the component. */
const COLOR_FROM_ELSEWHERE = /\{|\bclass:bg-|\bswatch-/;

/**
 * Whether `tag`, an element that holds nothing, is a small mark or a bar whose color says something
 * and that has no `color-key` of theme.css, so that forced colors leave it empty.
 */
function losesItsColor(tag: string): boolean {
  if (
    !/^<(?:span|div|i)\b/.test(tag) ||
    /\b(?:animate-pulse|color-key)\b|\bbg-system-text(?![\w/])/.test(tag)
  )
    return false;
  // A border of its own stays, in a system color.
  if (BAR.test(tag) && !/\bborder border-/.test(tag))
    return DATA_COLOR.test(tag) || /\bbg-(?:primary|brand)\b|\]\s*\.fill\b/.test(tag);
  if (/\babsolute\b/.test(tag)) return false;
  // Only Wrapped names its keys in a style of its own.
  if (/^<i class="key\b/.test(tag)) return true;
  const classes = tag.match(/class=(?:"[^"]*"|\{[^<]*?\}(?=[\s>]))/)?.[0] ?? "";
  return SMALL.test(tag)
    ? DATA_COLOR.test(tag) || COLOR_FROM_ELSEWHERE.test(classes.replace(/^class=\{/, "class="))
    : DATA_COLOR.test(tag) && /^class="\{\w+\}/.test(classes);
}

const packages = fileURLToPath(new URL("../../../../", import.meta.url));

describe("a small mark or a bar in a color of the data", () => {
  it("keeps its color with forced colors", { timeout: TREE_SCAN_TIMEOUT_MS }, () => {
    const files = packageSourceFiles(packages, { extensions: [".svelte"] });
    const marks = files.flatMap((file) => {
      const text = readFileSync(file, "utf8");
      return ["span", "div", "i"]
        .flatMap((name) => svelteElements(text, name))
        .filter((element) => !element.hasChildren)
        .map(({ start, end }) => ({ file, tag: text.slice(start, end) }));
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
      `<span class="size-2 rounded-full bg-foreground"></span>`,
      `<span class="h-2 w-2 rounded-full {severity(alert.severity, 'dot')}"></span>`,
      `<span class="{swatch} bg-glucose-low" aria-hidden="true"></span>`,
      `<span class="h-2 w-2 rounded-full" class:bg-status-normal={met}></span>`,
      `<span class="swatch-low size-3"></span>`,
      `<i class="key walked"></i>`,
      `<span class="h-full w-(--share) bg-(--band)"></span>`,
      `<div class="absolute left-(--mean) h-2.5 w-0.5 bg-lane"></div>`,
      `<div class="h-full w-(--progress) bg-primary"></div>`,
      `<span class="h-full w-(--share) rounded-full bg-brand"></span>`,
      `<div class="w-(--share) bg-lane forced-colors:bg-system-text/40"></div>`,
      `<span class="h-px {SEVERITY_STYLES[level].fill} w-[calc(100%*var(--progress))]"></span>`,
    ])
      expect(losesItsColor(lost), lost).toBe(true);
    for (const kept of [
      `<span class="size-2 rounded-full bg-(--dot) color-key"></span>`,
      `<span class="h-2 w-px bg-border"></span>`,
      `<svg class="size-3 bg-(--swatch)"></svg>`,
    ])
      expect(losesItsColor(kept), kept).toBe(false);
  });
});
