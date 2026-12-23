import { dirname, resolve } from "node:path";
import { parse } from "svelte/compiler";
import ts from "typescript";
import { codeRoots, forEachCodeNode, parseTemplateCode, type CodeRoot } from "./source-parse";
import { directives, extractable, isDeveloperCall } from "./wuchale-extract";

/** A lower-case text that the code puts into a sentence, where wuchale does not extract it. */
export interface SentencePart {
  /** The text, with `{0}` for each value a template holds. */
  text: string;
  /** The file that holds the text, which can differ from the file that holds the sentence. */
  path: string;
  line: number;
}

/** Gives the source of a module, or undefined when there is none at the path. */
export type ReadSource = (path: string) => string | undefined;

interface Declared {
  /** The value or the default the name has, or the function it names. */
  value: ts.Node | undefined;
  root: CodeRoot;
  /** The block, function or file the name is declared in. */
  container: ts.Node;
}

interface Module {
  path: string;
  source: string;
  roots: CodeRoot[];
  declared: Map<string, Declared[]>;
  imports: Map<string, { specifier: string; name: string }>;
}

interface Scope {
  module: Module;
  root: CodeRoot;
  /** The properties still to read off the value, the next one last; `ANY` for a computed one. */
  properties: string[];
}

export interface AstNode {
  type: string;
  start: number;
  end: number;
  [key: string]: unknown;
}

const ANY = "*";

/** Runes that give the value they are passed. */
const VALUE_RUNES = new Set(["$derived", "$derived.by", "$state", "$bindable"]);

/** Words, not a CSS class, a key such as sidebar:state, a name such as iAPS, or a unit. */
const WORDS = /^(?!(?:g|kcal)$)[a-z]+(?:[,.;:?!]*(?:\s|$)|(?:-[a-z]+)+[,.;:?!]*\s)/;

/** Attributes that hold code, not text a person reads. */
const CODE_ATTRIBUTE = /^(?:class|style|href|src|id|d|transform|data-.*|.*[Cc]lass)$/;

/**
 * Finds each lower-case text put into a sentence. Wuchale does not extract a string in code that
 * starts in lower case, so such a text stays English in every language, and its place in the
 * sentence is fixed to the English word order.
 *
 * A sentence is markup text, or a template or a `+` that holds a string wuchale extracts. The parts
 * are the strings that a value in it can be: through `?:`, `??`, `||`, `&&`, a constant, the
 * default of a parameter or a prop, an object of texts, and a function of the same file or of a
 * module the file imports. It does not see a text passed as an argument or a prop, collected in an
 * array, made by a method, or imported through a module that re-exports it. A `@wc-ignore` or
 * `@wc-include` comment on the text, or on code that holds it, takes the text out. So does a
 * sentence that only a developer reads (`isDeveloperCall`).
 */
export function sentencePartFinder(read: ReadSource, sourceRoot: string) {
  const modules = new Map<string, Module | undefined>();

  function load(path: string): Module | undefined {
    if (!modules.has(path)) {
      const source = read(path);
      modules.set(path, source === undefined ? undefined : readModule(path, source));
    }
    return modules.get(path);
  }

  function imported(from: Module, specifier: string): Module | undefined {
    const base = specifier.startsWith("#lib/")
      ? resolve(sourceRoot, specifier.slice(1))
      : specifier.startsWith(".")
        ? resolve(dirname(from.path), specifier)
        : undefined;
    if (base === undefined) return undefined;
    return load(base.replace(/\.js$/, ".ts")) ?? load(`${base}.ts`);
  }

  function parts(
    node: ts.Node,
    scope: Scope,
    found: Map<string, SentencePart>,
    path: readonly ts.Node[] = []
  ): void {
    if (path.includes(node)) return;
    const visit = (next: ts.Node | undefined, at = scope) => {
      if (next) parts(next, at, found, [...path, node]);
    };
    const { module, root, properties } = scope;

    if (ts.isStringLiteralLike(node) || ts.isTemplateExpression(node)) {
      const text = textOf(node);
      if (!WORDS.test(text) || isMarked(node, root.file)) return;
      const at = root.origin + node.getStart(root.file);
      const line = module.source.slice(0, at).split("\n").length;
      found.set(`${module.path}:${at}`, { text, path: module.path, line });
      if (ts.isTemplateExpression(node)) {
        for (const { expression } of node.templateSpans) visit(expression);
      }
    } else if (
      ts.isParenthesizedExpression(node) ||
      ts.isAsExpression(node) ||
      ts.isSatisfiesExpression(node) ||
      ts.isNonNullExpression(node)
    ) {
      visit(node.expression);
    } else if (ts.isConditionalExpression(node)) {
      visit(node.whenTrue);
      visit(node.whenFalse);
    } else if (ts.isBinaryExpression(node)) {
      const operator = node.operatorToken.kind;
      const either =
        operator === ts.SyntaxKind.QuestionQuestionToken || operator === ts.SyntaxKind.BarBarToken;
      if (either) visit(node.left);
      if (either || operator === ts.SyntaxKind.AmpersandAmpersandToken) visit(node.right);
    } else if (ts.isPropertyAccessExpression(node)) {
      visit(node.expression, { ...scope, properties: [...properties, node.name.text] });
    } else if (ts.isElementAccessExpression(node)) {
      visit(node.expression, { ...scope, properties: [...properties, ANY] });
    } else if (ts.isObjectLiteralExpression(node)) {
      const wanted = properties.at(-1);
      if (wanted === undefined) return;
      const rest = { ...scope, properties: properties.slice(0, -1) };
      for (const property of node.properties) {
        if (!ts.isPropertyAssignment(property)) continue;
        if (wanted === ANY || property.name.getText(root.file) === wanted) {
          visit(property.initializer, rest);
        }
      }
    } else if (ts.isIdentifier(node)) {
      const own = declarationsOf(module, node);
      for (const { value, root: at } of own) visit(value, { ...scope, root: at });
      const from = own.length === 0 ? module.imports.get(node.text) : undefined;
      const theirs = from && imported(module, from.specifier);
      if (!from || !theirs) return;
      for (const { value, root: at, container } of theirs.declared.get(from.name) ?? []) {
        if (ts.isSourceFile(container)) visit(value, { module: theirs, root: at, properties });
      }
    } else if (ts.isCallExpression(node)) {
      const callee = node.expression.getText(root.file);
      if (VALUE_RUNES.has(callee)) {
        visit(node.arguments[0]);
      } else if (ts.isIdentifier(node.expression)) {
        visit(node.expression);
      }
    } else if (ts.isFunctionLike(node) && "body" in node && node.body) {
      if (!ts.isBlock(node.body)) return visit(node.body);
      forEachCodeNode([{ ...root, node: node.body }], (each) => {
        if (ts.isFunctionLike(each)) return false;
        if (ts.isReturnStatement(each)) visit(each.expression);
      });
    }
  }

  return function sentenceParts(path: string): SentencePart[] {
    const module = load(path);
    if (!module) return [];
    const found = new Map<string, SentencePart>();
    for (const root of module.roots) {
      forEachCodeNode([root], (node) => {
        for (const value of sentenceValues(node)) {
          parts(value, { module, root, properties: [] }, found);
        }
      });
    }
    if (path.endsWith(".svelte")) {
      for (const root of sentenceExpressions(module.source)) {
        parts(root.node, { module, root, properties: [] }, found);
      }
    }
    return [...found.values()];
  };
}

export function textOf(node: ts.StringLiteralLike | ts.TemplateExpression): string {
  return ts.isTemplateExpression(node)
    ? node.head.text + node.templateSpans.map((span) => `{0}${span.literal.text}`).join("")
    : node.text;
}

/** Whether a wuchale comment before the text, or before code that holds it, settles its extraction. */
export function isMarked(text: ts.Node, file: ts.SourceFile): boolean {
  for (let node = text; node && !ts.isSourceFile(node); node = node.parent) {
    const comments = directives(node, file);
    if (comments.includes("@wc-ignore") || comments.includes("@wc-include")) return true;
  }
  return false;
}

/** The values a template or a `+` puts into a sentence; none for code that is not a sentence. */
function sentenceValues(node: ts.Node): readonly ts.Expression[] {
  if (isDeveloperCall(node)) return [];
  if (ts.isTemplateExpression(node)) {
    if (!extractable(textOf(node), node.head.text === "")) return [];
    return node.templateSpans.map((span) => span.expression);
  }
  const joined = isJoin(node) && !isJoin(node.parent) ? operandsOf(node) : [];
  const isSentence = joined.some(
    (part) =>
      (ts.isStringLiteralLike(part) || ts.isTemplateExpression(part)) &&
      extractable(textOf(part), ts.isTemplateExpression(part) && part.head.text === "")
  );
  return isSentence ? joined : [];
}

function isJoin(node: ts.Node): node is ts.BinaryExpression {
  return ts.isBinaryExpression(node) && node.operatorToken.kind === ts.SyntaxKind.PlusToken;
}

function operandsOf(node: ts.Expression): ts.Expression[] {
  return isJoin(node) ? [...operandsOf(node.left), ...operandsOf(node.right)] : [node];
}

function readModule(path: string, source: string): Module {
  const roots = codeRoots(path, source);
  const module: Module = { path, source, roots, declared: new Map(), imports: new Map() };
  forEachCodeNode(roots, (node, root) => {
    if (ts.isImportDeclaration(node) && ts.isStringLiteral(node.moduleSpecifier)) {
      const bindings = node.importClause?.namedBindings;
      if (!bindings || !ts.isNamedImports(bindings)) return;
      for (const { name, propertyName } of bindings.elements) {
        module.imports.set(name.text, {
          specifier: node.moduleSpecifier.text,
          name: (propertyName ?? name).text,
        });
      }
      return;
    }
    if (
      !ts.isVariableDeclaration(node) &&
      !ts.isFunctionDeclaration(node) &&
      !ts.isParameter(node) &&
      !ts.isBindingElement(node)
    ) {
      return;
    }
    if (!node.name || !ts.isIdentifier(node.name)) return;
    const value = ts.isFunctionDeclaration(node) ? node : node.initializer;
    const declared = module.declared.get(node.name.text) ?? [];
    declared.push({ value, root, container: containerOf(node) });
    module.declared.set(node.name.text, declared);
  });
  return module;
}

function containerOf(declaration: ts.Node): ts.Node {
  let node = declaration.parent;
  while (!ts.isBlock(node) && !ts.isSourceFile(node) && !ts.isFunctionLike(node)) {
    node = node.parent;
  }
  return node;
}

/**
 * What a name stands for where it is used: the declaration of the nearest scope, else those at the
 * top of the scripts and in the `{@const}` tags, which markup reads.
 */
function declarationsOf(module: Module, name: ts.Identifier): Declared[] {
  const declared = module.declared.get(name.text) ?? [];
  for (let node: ts.Node | undefined = name.parent; node; node = node.parent) {
    const near = declared.filter(({ container }) => container === node);
    if (near.length > 0) return near;
  }
  return declared.filter(({ container }) => ts.isSourceFile(container));
}

/** The code of an expression tag, with a comment that stands before the expression. */
export function tagCode(source: string, tag: AstNode): CodeRoot {
  const start = tag.start + 1;
  const { node, file, at } = parseTemplateCode(source.slice(start, tag.end - 1));
  return { node, file, origin: start - at };
}

/** The expressions of the markup that sit in text, and those of attributes that hold text too. */
function sentenceExpressions(source: string): CodeRoot[] {
  const found: CodeRoot[] = [];
  const hasWords = (nodes: AstNode[]) =>
    nodes.some((node) => node.type === "Text" && /\p{L}/u.test(String(node.data)));
  const visit = (value: unknown, inText: boolean): void => {
    if (typeof value !== "object" || value === null) return;
    if (Array.isArray(value)) return value.forEach((each) => visit(each, inText));
    const node = value as AstNode;
    if (node.type === "Attribute") {
      const isText = Array.isArray(node.value) && !CODE_ATTRIBUTE.test(String(node.name));
      return visit(node.value, isText && hasWords(node.value as AstNode[]));
    }
    if (node.type === "Fragment") {
      const nodes = node.nodes as AstNode[];
      return visit(nodes, inText || hasWords(nodes));
    }
    if (node.type === "ExpressionTag") {
      if (!inText) return;
      found.push(tagCode(source, node));
      return;
    }
    Object.values(node).forEach((each) => visit(each, inText));
  };
  visit(parse(source, { modern: true }).fragment, false);
  return found;
}
