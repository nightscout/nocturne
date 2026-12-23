import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename, relative } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { codeRoots, forEachCodeNode } from "../test-utils/source-parse";
import { sourceFiles, UI_SRC } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";
import { directives } from "../test-utils/wuchale-extract";

/**
 * Wuchale reads `.svelte` and `.svelte.{js,ts}` files and the `+page` and `+layout` modules. A
 * label in any other `.ts` file is never extracted, so every locale shows it in English. The words
 * a person reads go in a `.svelte.ts` module as functions, keyed by the id the plain module keeps.
 *
 * The sentence guard in `plain-ts-copy-guard.test.ts` cannot tell a one-word label ("Low") from an
 * enum value. This one reads the property it sits in: a string literal that holds a capital or a
 * space, as the value of an object property named `label`, `name`, `description`, `title` or
 * `placeholder`, in a plain `.ts` module under `lib` or in `@nocturne/ui`. A property behind
 * `@wc-ignore` is not counted, and neither is a fixture file.
 */
const LIB = fileURLToPath(new URL("..", import.meta.url));

const LABEL_PROPERTIES = new Set(["label", "name", "description", "title", "placeholder"]);
const FIXTURE = /[.-]fixtures?\.ts$/;

/** One entry per file: why its properties are not text a person reads, and how many it holds. */
const ALLOWED: Record<string, [reason: string, hits: number]> = {
  "components/wrapped/share/intents.ts": [
    "product names of the networks a link is shared to, which no locale translates",
    9,
  ],
  "server/guest-session-auth.ts": [
    "server hook: the placeholder name of a guest session, in code that has no translation context",
    1,
  ],
  "server/telemetry-redaction.ts": ["a URL path placeholder the redactor matches, never shown", 1],
  "../../node_modules/@nocturne/ui/src/lib/components/ui/input/index.ts": [
    "the classes of the input's title variant, not text",
    1,
  ],
};

const ignored = (node: ts.Node, file: ts.SourceFile): boolean => {
  for (let n: ts.Node | undefined = node; n && !ts.isSourceFile(n); n = n.parent) {
    if (directives(n, file).includes("@wc-ignore")) return true;
  }
  return false;
};

const readsAsWords = (text: string) => /\p{L}/u.test(text) && /\s|\p{Lu}/u.test(text);

/** The literal text a property value can show: through wrappers, both arms of a choice, a template. */
function shownTexts(node: ts.Expression): string[] {
  if (
    ts.isParenthesizedExpression(node) ||
    ts.isAsExpression(node) ||
    ts.isSatisfiesExpression(node) ||
    ts.isNonNullExpression(node)
  ) {
    return shownTexts(node.expression);
  }
  if (ts.isConditionalExpression(node)) {
    return [...shownTexts(node.whenTrue), ...shownTexts(node.whenFalse)];
  }
  if (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) return [node.text];
  if (ts.isTemplateExpression(node)) {
    return [node.head.text + node.templateSpans.map((span) => span.literal.text).join("")];
  }
  return [];
}

function labels(source: string, fileName = "module.ts"): string[] {
  if (/@wc-ignore-file\b/.test(source)) return [];
  const found: string[] = [];

  forEachCodeNode(codeRoots(fileName, source), (node, { file }) => {
    if (ts.isTypeNode(node) || ts.isImportDeclaration(node) || ts.isExportDeclaration(node)) {
      return false;
    }
    if (
      ts.isPropertyAssignment(node) &&
      (ts.isIdentifier(node.name) || ts.isStringLiteral(node.name)) &&
      LABEL_PROPERTIES.has(node.name.text) &&
      !ignored(node, file)
    ) {
      const property = node.name.text;
      const words = shownTexts(node.initializer).filter(readsAsWords);
      if (words.length > 0) {
        found.push(...words.map((text) => `${property}: ${text}`));
        return false;
      }
    }
  });

  return found;
}

function plainTsFiles(): string[] {
  return [LIB, UI_SRC]
    .flatMap((root) =>
      sourceFiles(root, {
        extensions: [".ts"],
        skip: ["generated", "test-stubs", "test-utils"],
      })
    )
    .filter(
      (path) =>
        !/\.test\.ts$|\.svelte\.ts$|\.d\.ts$|^\+(page|layout)/.test(basename(path)) &&
        !FIXTURE.test(basename(path))
    );
}

const relativePath = (path: string) => relative(LIB, path).replaceAll("\\", "/");

describe("labels in plain .ts files", () => {
  const files = plainTsFiles();
  const found = new Map(
    files.map((path) => [relativePath(path), labels(readFileSync(path, "utf8"), path)])
  );

  it(
    "holds exactly the labels each file is listed with, and none in an unlisted file",
    () => {
      expect(files.some((path) => relativePath(path) === "components/alerts/types.ts")).toBe(true);
      const mismatched = [...new Set([...found.keys(), ...Object.keys(ALLOWED)])]
        .filter((path) => (found.get(path)?.length ?? 0) !== (ALLOWED[path]?.[1] ?? 0))
        .map(
          (path) =>
            `${path}: ${found.get(path)?.length ?? 0} found, ${ALLOWED[path]?.[1] ?? 0} listed ` +
            `(${(found.get(path) ?? []).slice(0, 3).join("; ")})`
        );
      expect(mismatched).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("gives every allowlist entry a reason", () => {
    for (const [path, [reason]] of Object.entries(ALLOWED)) {
      expect(reason.trim(), path).not.toBe("");
    }
  });

  it("sees a label in a plain module", () => {
    for (const source of [
      `export const LEVELS = [{ value: 1, label: "Low" }];`,
      `export const ITEM = { name: "Test strips" };`,
      `const x = { "description": "CGM readings" };`,
      "const x = { title: `Insulin` };",
      `export const sound = { name: "Urgent Alarm", description: "Loud, attention-grabbing alarm" };`,
      "const x = { label: `Low ${reading}` };",
      `const x = { label: "Low reading" as const };`,
      `const x = { name: "Low reading" satisfies string };`,
      `const x = { label: ("Low reading")! };`,
      `const x = { label: ("Low reading") };`,
      `const x = { label: ok ? "Low reading" : "High reading" };`,
      `const x = { label: ok ? "mg/dl" : "High reading" };`,
    ]) {
      expect(labels(source), source).not.toEqual([]);
    }
  });

  it("leaves a property that is not a label", () => {
    for (const source of [
      `export const x = { label: "mg/dl" };`,
      `export const x = { id: "Low" };`,
      `export const x = { label: someValue };`,
      `export const x = { color: "Dark Red" };`,
      `// @wc-ignore\nexport const x = { name: "Guest" };`,
      `type Item = { label: "Low" };`,
      `// @wc-ignore-file
export const x = { name: "Guest user" };`,
      `const x = { label: ok ? "mg/dl" : "ml" };`,
    ]) {
      expect(labels(source), source).toEqual([]);
    }
  });
});
