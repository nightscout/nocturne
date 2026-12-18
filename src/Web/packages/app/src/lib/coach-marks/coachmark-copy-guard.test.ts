import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { sourceFiles } from "../test-utils/source-files";
import { codeRoots, forEachCodeNode } from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * Copy in an inline `{@attach}` is not extracted, so it lives in functions in `copy.svelte.ts` and
 * a call site refers to it by key.
 *
 * It reads the syntax tree: a call is `coachmark(...)`, and a string is a string or template
 * literal, or a concatenation that opens with one, given to a `title`, `description` or `label`
 * property or opening a `steps` array, anywhere in its arguments. A comment or a string that only
 * holds that text is not a call or a property. Copy reached through a variable, or a literal built
 * by concatenation behind a call, is not seen.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));

const COPY_PROPERTIES = ["title", "description", "label"];

function opensWithString(node: ts.Expression): boolean {
  if (ts.isBinaryExpression(node)) return opensWithString(node.left);
  return (
    ts.isStringLiteral(node) ||
    ts.isNoSubstitutionTemplateLiteral(node) ||
    ts.isTemplateExpression(node)
  );
}

function isInlineCopy(node: ts.Node): boolean {
  if (!ts.isPropertyAssignment(node) || !ts.isIdentifier(node.name)) return false;
  if (COPY_PROPERTIES.includes(node.name.text)) return opensWithString(node.initializer);
  if (node.name.text !== "steps" || !ts.isArrayLiteralExpression(node.initializer)) return false;
  const [first] = node.initializer.elements;
  return first !== undefined && (ts.isObjectLiteralExpression(first) || opensWithString(first));
}

function hasInlineCopy(call: ts.CallExpression): boolean {
  const visit = (node: ts.Node): boolean =>
    isInlineCopy(node) || ts.forEachChild(node, (child) => visit(child) || undefined) === true;
  return call.arguments.some(visit);
}

/** The text of each `coachmark(...)` call in a source that writes its copy inline. */
function inlineCopyIn(fileName: string, text: string): string[] {
  const calls: string[] = [];
  forEachCodeNode(codeRoots(fileName, text), (node, { file }) => {
    if (
      ts.isCallExpression(node) &&
      ts.isIdentifier(node.expression) &&
      node.expression.text === "coachmark" &&
      hasInlineCopy(node)
    ) {
      calls.push(node.getText(file));
    }
  });
  return calls;
}

describe("coachmark copy", () => {
  it(
    "is not written inline at a call site",
    () => {
      const offenders = sourceFiles(SRC, {
        extensions: [".svelte", ".ts"],
        skip: ["generated"],
      })
        .filter((file) => !/\.test\.(svelte|ts)$/.test(file))
        .filter((file) => inlineCopyIn(file, readFileSync(file, "utf8")).length > 0);
      expect(offenders.map((file) => file.slice(SRC.length))).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("recognises each inline shape", () => {
    const inline = (code: string) => inlineCopyIn("a.ts", code);

    expect(inline(`coachmark({ key: "a", title: "Hi", description: "There" })`)).toHaveLength(1);
    expect(inline("coachmark({ key: 'a', description: `Hi ${x}` })")).toHaveLength(1);
    expect(inline(`coachmark({ key: "a", steps: [{ title: t, description: d }] })`)).toHaveLength(
      1
    );
    expect(inline(`coachmark({ key: "a", steps: ["One", "Two"] })`)).toHaveLength(1);
    expect(inline(`coachmark({ key: "a", action: { label: "Go", href: "/x" } })`)).toHaveLength(1);
    expect(inline(`coachmark({ key: "a", title: "Hi " + name })`)).toHaveLength(1);
  });

  it("recognises inline copy in a call in markup", () => {
    const text = `<div {@attach coachmark({ key: "a", title: "Hi" })}>x</div>`;

    expect(inlineCopyIn("a.svelte", text)).toHaveLength(1);
  });

  it("allows copy taken by key", () => {
    const inline = (code: string) => inlineCopyIn("a.ts", code);

    expect(inline(`coachmark({ ...coachFor("a"), completeOn: { event: "click" } })`)).toEqual([]);
    expect(inline(`coachmark({ key: "a", ...inviteLinkCopy(expiryLabel) })`)).toEqual([]);
    expect(inline(`coachmark({ key: "a", steps: [step(1)], title: titleFor("a") })`)).toEqual([]);
  });

  it("does not count a call or copy written in a comment or a string", () => {
    const inline = (code: string) => inlineCopyIn("a.ts", code);

    expect(inline(`// coachmark({ key: "a", title: "Hi" })`)).toEqual([]);
    expect(inline(`const note = 'coachmark({ key: "a", title: "Hi" })';`)).toEqual([]);
    expect(inline(`coachmark({ key: "a" /* title: "Hi" */ })`)).toEqual([]);
    expect(inline(`coachmark({ key: "a", note: "title: 'Hi', steps: [{}]" })`)).toEqual([]);
    expect(inline(`coachmark({ key: "a", // label: "Go"\n})`)).toEqual([]);
  });

  it("finds a call whose arguments hold parentheses in a string or a comment", () => {
    const text = `coachmark({ key: "a", /* ) */ title: "Hi (there" }); other(")");`;

    expect(inlineCopyIn("a.ts", text)).toHaveLength(1);
  });
});
