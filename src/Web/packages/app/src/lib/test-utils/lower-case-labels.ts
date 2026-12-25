import { parse } from "svelte/compiler";
import ts from "typescript";
import { codeRoots, forEachCodeNode, type CodeRoot } from "./source-parse";
import { isMarked, tagCode, textOf, type AstNode, type SentencePart } from "./sentence-parts";

/** Attributes of an element or a component that hold a text a person reads. */
const LABEL_ATTRIBUTE =
  /^(?:label|title|unit|note|detail|description|caption|placeholder|text|aria-(?:label|description|valuetext|roledescription)|heading|subtitle|suffix|hint|summary|message|alt|tooltip|\w+Label)$/;

/** Properties of an object that hold a text a person reads. */
const LABEL_PROPERTY =
  /^(?:label|unit|note|detail|description|caption|placeholder|heading|subtitle|suffix|hint|tooltip)$/;

/** Words in lower case, also "e.g. 70", "n/a" and "steps/day", not a key such as sidebar:state. */
const LOWER_CASE = /^(?:e\.g\.|[a-z]+(?:[-/][a-z]+)*[,.;:?!]*(?:\s|$))/;

/** Two words or more: one word passed to a snippet is a key, such as "above". */
const LOWER_CASE_WORDS = /^[a-z]+[,.;:?!]*\s+\S/;

/**
 * Finds each lower-case text that stands alone as a label, where wuchale does not extract it: in an
 * attribute or a property with the name of a label, as the text of an element, and with two words
 * or more as an argument of a `{@render}`. It reads a literal, also through `?:`, `??`, `||` and
 * `&&`. It does not see a text that a constant or a function gives, or one passed as an argument in
 * code. A `@wc-include` or `@wc-ignore` comment on the text, or on code that holds it, takes it
 * out. A `<!-- @wc-ignore -->` or `<!-- @wc-include -->` comment before an element does not.
 */
export function lowerCaseLabels(path: string, source: string): SentencePart[] {
  const found: SentencePart[] = [];
  const add = (text: string, at: number) =>
    found.push({ text, path, line: source.slice(0, at).split("\n").length });

  const read = (node: ts.Node, root: CodeRoot, pattern = LOWER_CASE): void => {
    for (const literal of literalsOf(node)) {
      const text = textOf(literal);
      if (pattern.test(text) && !isMarked(literal, root.file)) {
        add(text, root.origin + literal.getStart(root.file));
      }
    }
  };

  for (const root of codeRoots(path, source)) {
    forEachCodeNode([root], (node) => {
      if (!ts.isPropertyAssignment(node)) return;
      if (ts.isIdentifier(node.name) && LABEL_PROPERTY.test(node.name.text)) {
        read(node.initializer, root);
      }
    });
  }
  if (!path.endsWith(".svelte")) return found;

  const visit = (value: unknown): void => {
    if (typeof value !== "object" || value === null) return;
    if (Array.isArray(value)) return value.forEach(visit);
    const node = value as AstNode;
    if (node.type === "Attribute" && LABEL_ATTRIBUTE.test(String(node.name))) {
      const parts = (Array.isArray(node.value) ? node.value : [node.value]) as AstNode[];
      const [only] = parts;
      if (parts.length === 1 && only.type === "Text" && LOWER_CASE.test(String(only.data))) {
        add(String(only.data), only.start);
      } else if (parts.length === 1 && only.type === "ExpressionTag") {
        const code = tagCode(source, only);
        read(code.node, code);
      }
    }
    if (node.type === "Fragment") {
      for (const tag of node.nodes as AstNode[]) {
        if (tag.type !== "ExpressionTag") continue;
        const code = tagCode(source, tag);
        read(code.node, code);
      }
    }
    if (node.type === "RenderTag") {
      const { start, end } = node.expression as AstNode;
      const code = tagCode(source, { ...node, start: start - 1, end: end + 1 });
      if (ts.isCallExpression(code.node)) {
        for (const argument of code.node.arguments) read(argument, code, LOWER_CASE_WORDS);
      }
    }
    Object.values(node).forEach(visit);
  };
  visit(parse(source, { modern: true }).fragment);
  return found;
}

/** The texts a value can be, without following a name or a call. */
function literalsOf(node: ts.Node): (ts.StringLiteralLike | ts.TemplateExpression)[] {
  if (ts.isStringLiteralLike(node) || ts.isTemplateExpression(node)) return [node];
  if (
    ts.isParenthesizedExpression(node) ||
    ts.isAsExpression(node) ||
    ts.isSatisfiesExpression(node)
  ) {
    return literalsOf(node.expression);
  }
  if (ts.isConditionalExpression(node)) {
    return [...literalsOf(node.whenTrue), ...literalsOf(node.whenFalse)];
  }
  if (ts.isBinaryExpression(node)) {
    const operator = node.operatorToken.kind;
    const either =
      operator === ts.SyntaxKind.QuestionQuestionToken || operator === ts.SyntaxKind.BarBarToken;
    if (either) return [...literalsOf(node.left), ...literalsOf(node.right)];
    if (operator === ts.SyntaxKind.AmpersandAmpersandToken) return literalsOf(node.right);
  }
  return [];
}
