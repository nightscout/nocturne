import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { basename } from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "svelte/compiler";
import ts from "typescript";
import { CHAPTER_IDS } from "../components/wrapped/engine/chapter-ids";
import { sourceFiles } from "../test-utils/source-files";
import { codeRoots, forEachCodeNode, parseTypeScript } from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * wuchale extracts a string literal that starts with a capital letter, and every chapter id does,
 * so `CHAPTERS[entry?.chapter ?? "Cover"]` in a component is rendered as the catalogue's word for
 * it ("Portada") and the lookup throws. Chapter ids come from `chapter-ids.ts`, a plain module
 * wuchale never reads: `COVER_CHAPTER`, `CREW_CHAPTER` or `CHAPTER_IDS` itself.
 *
 * This reads the syntax tree and flags a chapter id written as a literal where the code uses it as
 * an id: compared with, a `??` or `||` operand, an index, a `case`, the receiver of `.includes`, an
 * initialiser (variable, destructuring default, parameter default), a `chapter` property, or the
 * value of a `chapter` attribute in markup, static or an expression. Parentheses, `as`,
 * `satisfies`, `!` and the branches of a ternary are looked through. The same word as a label (an
 * attribute or property of another name, as in the chapter titles, or an array of labels) is copy,
 * and is left to the catalogue. It checks `.svelte` and `.svelte.{js,ts}` files, the ones wuchale
 * extracts from.
 *
 * It scans the app only, not every package as the key guard does: chapter ids exist only there.
 *
 * It does not see an id built by concatenation or copied out of a template literal with a
 * placeholder, nor one passed as a call argument or returned.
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

/**
 * The outermost expression that has the same value as `node`: through wrappers and ternary
 * branches.
 */
function outermost(node: ts.Node): ts.Node {
  let current = node;
  for (;;) {
    const { parent } = current;
    const wraps =
      ts.isParenthesizedExpression(parent) ||
      ts.isAsExpression(parent) ||
      ts.isSatisfiesExpression(parent) ||
      ts.isNonNullExpression(parent) ||
      (ts.isConditionalExpression(parent) && parent.condition !== current);
    if (!wraps) return current;
    current = parent;
  }
}

function usedAsId(literal: ts.Node): boolean {
  const node = outermost(literal);
  const { parent } = node;
  if (ts.isBinaryExpression(parent)) return OPERATORS.includes(parent.operatorToken.kind);
  if (ts.isElementAccessExpression(parent)) return parent.argumentExpression === node;
  if (ts.isCaseClause(parent)) return parent.expression === node;
  if (ts.isVariableDeclaration(parent) || ts.isBindingElement(parent) || ts.isParameter(parent)) {
    return parent.initializer === node;
  }
  if (ts.isArrayLiteralExpression(parent)) {
    const call = outermost(parent).parent;
    return (
      ts.isPropertyAccessExpression(call) &&
      call.name.text === "includes" &&
      call.expression === outermost(parent)
    );
  }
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
  start?: number;
  end?: number;
  expression?: { start: number; end: number };
  [key: string]: unknown;
}

/** The `chapter` attributes of a template that hold a chapter id as their whole value. */
function chapterAttributes(source: string): string[] {
  const found: string[] = [];
  const visit = (value: unknown): void => {
    if (typeof value !== "object" || value === null) return;
    const node = value as MarkupNode;
    if (node.type === "Attribute" && node.name === "chapter") {
      const parts = (Array.isArray(node.value) ? node.value : [node.value]) as MarkupNode[];
      const [only] = parts;
      if (parts.length === 1 && only.type === "Text" && IDS.has(only.data ?? "")) {
        found.push(`chapter="${only.data}"`);
      } else if (parts.length === 1 && only.type === "ExpressionTag" && only.expression) {
        const code = source.slice(only.expression.start, only.expression.end);
        const file = parseTypeScript("attribute.ts", `(${code})`);
        forEachCodeNode([{ node: file, file, origin: 0 }], (inner) => {
          if (isId(inner) && ts.isExpressionStatement(outermost(inner).parent)) {
            found.push(`chapter={${code}}`);
          }
        });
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
  if (fileName.endsWith(".svelte")) found.push(...chapterAttributes(source));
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
      `const c = "Cover" as ChapterId;`,
      `const c = "Cover" satisfies ChapterId;`,
      `const look = CHAPTERS[("Cover")];`,
      `const look = CHAPTERS[ok ? "Cover" : other];`,
      `let { chapter = "Cover" } = $props();`,
      `function show(chapter = "Cover") {}`,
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
      `<Sky chapter={"Cover"} />`,
      `<Sky chapter={ok ? "Cover" : other} />`,
      `<script>let { chapter = "Cover" } = $props();</script>`,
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
      `const labels = ["Meals", "Exercise"];`,
      `show(ok ? "Meals" : "Nights");`,
      `show("Back");`,
    ]) {
      expect(offences("a.svelte.ts", line), line).toEqual([]);
    }
    expect(offences("a.svelte", `<h1>Cover</h1><Sky chapter={COVER_CHAPTER} />`)).toEqual([]);
    for (const markup of [
      `<Button aria-label="Back" />`,
      `<Tab title="Meals">x</Tab>`,
      `<Tab title={"Meals"}>x</Tab>`,
    ]) {
      expect(offences("a.svelte", markup), markup).toEqual([]);
    }
    expect(offences("a.svelte", `<!-- <Sky chapter="Cover" /> -->`)).toEqual([]);
  });
});
