import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { codeRoots, forEachCodeNode } from "../test-utils/source-parse";
import { sourceFiles, UI_SRC } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";
import { directives, extractable } from "../test-utils/wuchale-extract";

/**
 * wuchale takes a template that starts with a placeholder and has words after it for text, so
 * `${base} flex w-full` goes to the translators, who can change the classes in one language. Put
 * the placeholder last.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));

/** A token seldom in a sentence, such as `w-full`, `hover:flex`, `!mt-0` or `[&>svg]:size-3`. */
const CLASS = /^(?:[!@-]?[a-z][a-z0-9]*[-:[]|\[)[^\s,;]*[a-z0-9\])%!]$/;
/** Tailwind classes that are also words. They count only beside a {@link CLASS}. */
const BARE =
  /^(?:absolute|block|border|contents|fixed|flex|grid|grow|hidden|inline|italic|outline|relative|ring|rounded|shadow|shrink|static|sticky|table|transition|truncate|underline|uppercase|visible)$/;

function classTemplates(source: string, fileName = "a.svelte"): string[] {
  if (/@wc-ignore-file\b/.test(source)) return [];
  const found: string[] = [];
  forEachCodeNode(codeRoots(fileName, source), (node, { file }) => {
    if (ts.isTypeNode(node) || directives(node, file).includes("@wc-ignore")) return false;
    if (!ts.isTemplateExpression(node) || node.head.text !== "") return;
    const text = node.templateSpans.map((span) => `{0}${span.literal.text}`).join("");
    const words = text.replaceAll("{0}", " ").split(/\s+/).filter(Boolean);
    const classes = words.every((word) => CLASS.test(word) || BARE.test(word));
    if (extractable(text, true) && classes && words.some((word) => CLASS.test(word))) {
      found.push(node.getText(file));
    }
  });
  return found;
}

describe("class strings that wuchale would extract", () => {
  it(
    "are nowhere in the app or in @nocturne/ui",
    () => {
      const files = [SRC, UI_SRC]
        .flatMap((root) =>
          sourceFiles(root, {
            extensions: [".svelte", ".svelte.ts"],
            skip: ["generated", "test-stubs", "test-utils", "test-fixtures"],
          })
        )
        .filter((path) => !/\.(?:test|spec)\./.test(basename(path)));
      expect(files.some((path) => path.endsWith("tabs-list.svelte"))).toBe(true);
      expect(
        files.flatMap((path) =>
          classTemplates(readFileSync(path, "utf8"), path).map((text) => `${path}: ${text}`)
        )
      ).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("tells classes from text", () => {
    const inScript = (code: string) => classTemplates(`<script lang="ts">${code}</script>`);
    for (const classes of [
      "flex items-center",
      "relative flex w-full",
      "border-dashed border-current",
      "print:stroke-2",
      "flex [&>svg]:size-3 !mt-0",
    ]) {
      expect(inScript(`const a = \`\${bar} ${classes}\`;`), classes).toHaveLength(1);
    }
    expect(inScript("const a = `flex w-max ${bar}`;")).toEqual([]);
    expect(inScript("const a = `${count} readings in the last 24 hours`;")).toEqual([]);
    expect(inScript("const a = `${step} single-step change`;")).toEqual([]);
    expect(inScript("const a = `${count} follow-up items left`;")).toEqual([]);
  });
});
