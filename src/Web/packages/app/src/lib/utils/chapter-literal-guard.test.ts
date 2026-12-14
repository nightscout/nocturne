import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename } from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "svelte/compiler";
import ts from "typescript";
import { CHAPTER_IDS } from "../components/wrapped/engine/chapter-ids";
import { sourceFiles } from "../test-utils/source-files";
import { codeRoots, forEachCodeNode } from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * wuchale extracts a string literal that starts with a capital letter, and every chapter id does,
 * so `CHAPTERS[entry?.chapter ?? "Cover"]` in a component is rendered as the catalogue's word for
 * it ("Portada") and the lookup throws. Chapter ids come from `chapter-ids.ts`, a plain module
 * wuchale never reads: `COVER_CHAPTER`, `CREW_CHAPTER` or `CHAPTER_IDS` itself.
 *
 * This reads the syntax tree and flags a chapter id written as a literal where the code uses it as
 * an id: compared with, a `??` or `||` operand, an index, a `case`, an initialiser, a `chapter`
 * property, or the value of a static attribute in markup. The same word as a label (a property of
 * another name, as in the chapter titles) or as text is copy, and is left to the catalogue. It
 * checks `.svelte` and `.svelte.{js,ts}` files, the ones wuchale extracts from.
 *
 * It does not see an id built by concatenation or copied out of a template literal with a
 * placeholder.
 */
const APP_SRC = fileURLToPath(new URL("../..", import.meta.url));

const IDS: ReadonlySet<string> = new Set(CHAPTER_IDS);

const isId = (node: ts.Node): node is ts.StringLiteral | ts.NoSubstitutionTemplateLiteral =>
  (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) && IDS.has(node.text);

const OPERATORS = [
  ts.SyntaxKind.EqualsEqualsToken,
  ts.SyntaxKind.EqualsEqualsEqualsToken,
  ts.SyntaxKind.ExclamationEqualsToken,
  ts.SyntaxKind.ExclamationEqualsEqualsToken,
  ts.SyntaxKind.QuestionQuestionToken,
  ts.SyntaxKind.BarBarToken,
];

function usedAsId(node: ts.Node): boolean {
  const { parent } = node;
  if (ts.isBinaryExpression(parent)) return OPERATORS.includes(parent.operatorToken.kind);
  if (ts.isElementAccessExpression(parent)) return parent.argumentExpression === node;
  if (ts.isCaseClause(parent)) return parent.expression === node;
  if (ts.isVariableDeclaration(parent)) return parent.initializer === node;
  if (ts.isArrayLiteralExpression(parent)) return true;
  if (ts.isPropertyAssignment(parent)) {
    return parent.initializer === node && parent.name.getText() === "chapter";
  }
  return false;
}

interface MarkupNode {
  type: string;
  name?: string;
  value?: unknown;
  data?: string;
  [key: string]: unknown;
}

function markupAttributes(source: string): string[] {
  const found: string[] = [];
  const visit = (value: unknown): void => {
    if (typeof value !== "object" || value === null) return;
    const node = value as MarkupNode;
    if (node.type === "Attribute" && Array.isArray(node.value)) {
      const parts = node.value as MarkupNode[];
      if (parts.length === 1 && parts[0].type === "Text" && IDS.has(parts[0].data ?? "")) {
        found.push(`${node.name}="${parts[0].data}"`);
      }
    }
    Object.values(value).forEach(visit);
  };
  visit(parse(source, { modern: true }).fragment);
  return found;
}

function offences(fileName: string, source: string): string[] {
  const found: string[] = [];
  forEachCodeNode(codeRoots(fileName, source), (node, { file }) => {
    if (isId(node) && usedAsId(node)) {
      found.push(node.parent.getText(file).replace(/\s+/g, " "));
    }
  });
  if (fileName.endsWith(".svelte")) found.push(...markupAttributes(source));
  return found;
}

describe("chapter ids in wuchale-extracted files", () => {
  it(
    "never writes a chapter id as a string literal",
    () => {
      const found = sourceFiles(APP_SRC, {
        extensions: [".svelte", ".svelte.js", ".svelte.ts"],
        skip: ["dist", "build"],
      })
        .filter((file) => !/\.test\./.test(basename(file)))
        .flatMap((file) =>
          offences(file, readFileSync(file, "utf8")).map((line) => `${file}: ${line}`)
        );

      expect(found).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("recognises a chapter id used as an id in a script", () => {
    for (const line of [
      `const look = CHAPTERS[entry?.chapter ?? "Cover"];`,
      `const look = CHAPTERS["Cover"];`,
      `if (entry.chapter === "Crew") go();`,
      `if ("Odd" !== entry.chapter) go();`,
      `const id = entry.chapter || "Coda";`,
      `switch (x) { case "Meals": go(); }`,
      `const first: ChapterId = "Growth";`,
      `if (["Cover"].includes(entry.chapter)) go();`,
      `const entry = { chapter: "Back", seconds: 3 };`,
      "if (entry.chapter === `Moments`) go();",
    ]) {
      expect(offences("a.svelte.ts", line), line).toHaveLength(1);
    }
  });

  it("recognises a chapter id used as an id in markup", () => {
    for (const markup of [
      `<Sky chapter="Cover" />`,
      `<Sky chapter={entry?.chapter ?? "Cover"} />`,
      `<Sky chapter={CHAPTERS["Rhythm"].sky} />`,
      `<script>const look = CHAPTERS["Cover"];</script>`,
    ]) {
      expect(offences("a.svelte", markup), markup).toHaveLength(1);
    }
  });

  it("accepts the named constants and a chapter word used as copy", () => {
    for (const line of [
      `const look = CHAPTERS[entry?.chapter ?? COVER_CHAPTER];`,
      `if (entry.chapter === CREW_CHAPTER) go();`,
      `const titles = { Meals: "Meals", Nights: "Nights" };`,
      `const heading = "Cover story";`,
      `const label = "Back to the dashboard";`,
      `type Id = "Cover" | "Crew";`,
      `const note = 'entry.chapter === "Cover"';`,
      `// const look = CHAPTERS["Cover"];`,
    ]) {
      expect(offences("a.svelte.ts", line), line).toEqual([]);
    }
    expect(offences("a.svelte", `<h1>Cover</h1><Sky chapter={COVER_CHAPTER} />`)).toEqual([]);
    expect(offences("a.svelte", `<!-- <Sky chapter="Cover" /> -->`)).toEqual([]);
  });
});
