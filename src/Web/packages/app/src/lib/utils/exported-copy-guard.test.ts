import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename } from "node:path";
import { fileURLToPath } from "node:url";
import { codeRoots, forEachCodeNode } from "../test-utils/source-parse";
import { sourceFiles, UI_SRC } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";
import { directives, extractable } from "../test-utils/wuchale-extract";
import ts from "typescript";

/**
 * wuchale wraps a top-level declaration in a `.svelte.{js,ts}` module in `$derived` when its
 * initializer holds a string it extracts. Svelte refuses to export derived state, so the module
 * fails to compile under the dev transform and every page that imports it answers 500. Unit tests
 * never run that transform. Copy a module exports goes in a function body, built per call.
 *
 * A string counts when {@link extractable} says wuchale would extract it. Strings inside a function
 * and in type positions are not wrapped, nor is a node behind a `@wc-ignore` comment or a file
 * marked `@wc-ignore-file`.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));

function extractedStrings(node: ts.Node, file: ts.SourceFile): string[] {
  const found: string[] = [];

  forEachCodeNode([{ node, file, origin: 0 }], (each) => {
    if (ts.isFunctionLike(each) || ts.isClassLike(each) || ts.isTypeNode(each)) return false;
    if (directives(each, file).includes("@wc-ignore")) return false;

    if (ts.isStringLiteral(each) || ts.isNoSubstitutionTemplateLiteral(each)) {
      if (extractable(each.text, false)) found.push(each.text);
      return false;
    }

    if (ts.isTemplateExpression(each)) {
      const text =
        each.head.text + each.templateSpans.map((span) => `{0}${span.literal.text}`).join("");
      if (extractable(text, each.head.text === "")) found.push(each.getText());
      return false;
    }
  });

  return found;
}

function offences(source: string, fileName = "module.svelte.ts"): string[] {
  if (/@wc-ignore-file\b/.test(source)) return [];
  const [{ file }] = codeRoots(fileName, source);

  const exportedNames = new Set(
    file.statements
      .filter(ts.isExportDeclaration)
      .filter(
        (stmt) => !stmt.moduleSpecifier && stmt.exportClause && ts.isNamedExports(stmt.exportClause)
      )
      .flatMap((stmt) => (stmt.exportClause as ts.NamedExports).elements)
      .map((spec) => (spec.propertyName ?? spec.name).text)
  );

  return file.statements.filter(ts.isVariableStatement).flatMap((stmt) => {
    if (directives(stmt, file).includes("@wc-ignore")) return [];
    const exported = stmt.modifiers?.some((m) => m.kind === ts.SyntaxKind.ExportKeyword) ?? false;
    return stmt.declarationList.declarations
      .filter(
        (decl) => exported || (ts.isIdentifier(decl.name) && exportedNames.has(decl.name.text))
      )
      .flatMap((decl) =>
        decl.initializer
          ? extractedStrings(decl.initializer, file).map(
              (text) => `${decl.name.getText()}: ${text}`
            )
          : []
      );
  });
}

describe("exported top-level copy in .svelte.{js,ts} modules", () => {
  it(
    "keeps every extracted string out of an exported top-level initializer",
    () => {
      const modules = [SRC, UI_SRC]
        .flatMap((root) =>
          sourceFiles(root, {
            extensions: [".svelte.js", ".svelte.ts"],
            skip: ["generated"],
          })
        )
        .filter((path) => !/\.test\./.test(basename(path)));
      expect(
        modules.some((path) =>
          path.replaceAll("\\", "/").endsWith("lib/forms/submit-messages.svelte.ts")
        )
      ).toBe(true);

      const found = modules.flatMap((path) =>
        offences(readFileSync(path, "utf8"), path).map((offence) => `${path}: ${offence}`)
      );

      expect(found).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("recognises an exported string the transform would wrap", () => {
    for (const source of [
      `export const MESSAGE = "We couldn't save your changes.";`,
      "export const MESSAGE = `Too many attempts.`;",
      "export const MESSAGE = `Saved ${count} items.`;",
      "export const MESSAGE = `${count} items saved.`;",
      `export let MESSAGE = "Try again.";`,
      `export const LABELS = { info: "Info" };`,
      `export const LABELS = ["Critical", "Warning"] as const;`,
      `export const MESSAGE = ok ? "Saved." : "Not saved.";`,
      `const MESSAGE = "Try again.";\nexport { MESSAGE };`,
      `const MESSAGE = "Try again.";\nexport { MESSAGE as RETRY };`,
      `// @wc-ignore\nexport const A = "Try again.";\nexport const B = "Try again.";`,
    ]) {
      expect(offences(source), source).not.toEqual([]);
    }
  });

  it("leaves strings the transform does not wrap", () => {
    for (const source of [
      `export function message() { return "We couldn't save your changes."; }`,
      `export const message = () => "Try again.";`,
      `export const COOKIE = "nocturne-prefs";`,
      `export const STATES = ["firing", "acknowledged"] as const;`,
      `export const CODE = "OK";`,
      `export const MESSAGE = "";`,
      "export const MESSAGE = `${count}`;",
      "export const MESSAGE = `${count}px`;",
      `const MESSAGE = "Try again.";`,
      `export const tone: Record<"Info", string> = { info: "text-muted" };`,
      `export class Copy { label = "Save"; }`,
      `// @wc-ignore
export const NAMES = ["HbA1c", "A1c"] as const;`,
      `export const pref = make("key", /* @wc-ignore */ "HbA1c");`,
      `// @wc-ignore-file
export const MESSAGE = "Try again.";`,
    ]) {
      expect(offences(source), source).toEqual([]);
    }
  });
});
