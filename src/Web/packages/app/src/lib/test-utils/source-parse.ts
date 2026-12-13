import { parse } from "svelte/compiler";
import ts from "typescript";

export function parseTypeScript(fileName: string, text: string): ts.SourceFile {
  return ts.createSourceFile(fileName, text, ts.ScriptTarget.Latest, true);
}

export interface SvelteScript {
  /** True for `<script module>` or `<script context="module">`. */
  module: boolean;
  /** `lang` attribute, `js` when absent. */
  lang: string;
  /** Where the whole `<script>...</script>` element lies in the file. */
  start: number;
  end: number;
  /** The code between the tags, and where it lies in the file. */
  code: string;
  codeStart: number;
  file: ts.SourceFile;
}

export interface TemplateExpression {
  /** The expression, or the binding pattern, snippet parameter or `{@const}` declaration. */
  node: ts.Node;
  /** The file `node` belongs to: the expression alone, so `node.getText(file)` is its source. */
  file: ts.SourceFile;
  /** Where the expression lies in the `.svelte` file. */
  start: number;
  end: number;
  /**
   * Where `file`'s position 0 lies in the `.svelte` file, so `origin + node.getStart(file)` is the
   * node's place there.
   */
  origin: number;
}

/** A tree of code read from one source, and where `file`'s position 0 lies in the source. */
export interface CodeRoot {
  node: ts.Node;
  file: ts.SourceFile;
  origin: number;
}

/** An element or component of a `.svelte` template. */
export interface SvelteElement {
  start: number;
  end: number;
  /** Whether it holds anything between its tags; a self-closing element holds nothing. */
  hasChildren: boolean;
}

interface AstNode {
  type: string;
  start: number;
  end: number;
  [key: string]: unknown;
}

/** Nodes of the Svelte template that are not code; whatever else the parser puts there is code. */
const TEMPLATE_NODE =
  /^(?:Fragment|Text|Comment|[A-Za-z]+Tag|Attribute|SpreadAttribute|[A-Za-z]+Directive|[A-Za-z]+Block|[A-Za-z]*Element|Component|Svelte[A-Za-z]*)$/;

/** The module and instance scripts of a `.svelte` file, in the order the file holds them. */
export function svelteScripts(text: string): SvelteScript[] {
  const ast = parse(text, { modern: true });
  return [ast.module, ast.instance]
    .flatMap((script) => (script ? [script] : []))
    .sort((a, b) => a.start - b.start)
    .map((script) => {
      const lang = script.attributes.find((attribute) => attribute.name === "lang")?.value;
      const content = script.content as unknown as AstNode;
      const code = text.slice(content.start, content.end);
      return {
        module: script === ast.module,
        lang: Array.isArray(lang) && lang[0].type === "Text" ? lang[0].data : "js",
        start: script.start,
        end: script.end,
        code,
        codeStart: content.start,
        file: parseTypeScript("script.ts", code),
      };
    });
}

const hasSyntaxError = (file: ts.SourceFile) =>
  (file as unknown as { parseDiagnostics: unknown[] }).parseDiagnostics.length > 0;

/**
 * Code from the template: an expression, else a binding pattern or snippet parameter, else a
 * declaration such as a `{@const}`. Anything else is not code, and throws. `at` is where the slice
 * begins in `file`, which wraps it when it has to.
 */
export function parseTemplateCode(slice: string): {
  node: ts.Node;
  file: ts.SourceFile;
  at: number;
} {
  const asExpression = parseTypeScript("expression.ts", `(${slice})`);
  const expression = (asExpression.statements[0] as ts.ExpressionStatement).expression;
  if (!hasSyntaxError(asExpression) && ts.isParenthesizedExpression(expression)) {
    return { node: expression.expression, file: asExpression, at: 1 };
  }
  const asParameter = parseTypeScript("parameter.ts", `(${slice}) => 0`);
  if (!hasSyntaxError(asParameter)) {
    const arrow = (asParameter.statements[0] as ts.ExpressionStatement).expression;
    return { node: (arrow as ts.ArrowFunction).parameters[0], file: asParameter, at: 1 };
  }
  const asDeclaration = parseTypeScript("declaration.ts", slice);
  if (hasSyntaxError(asDeclaration)) {
    throw new Error(
      `The template code "${slice}" is not an expression, a pattern or a declaration`
    );
  }
  return { node: asDeclaration.statements[0], file: asDeclaration, at: 0 };
}

/**
 * Every expression, binding pattern and snippet parameter in the template of a `.svelte` file, in
 * file order, the scripts excluded, each parsed from its own source. Whatever sits in the template
 * and is not a template node is read as code, so a block the parser gains is found without being
 * listed here.
 */
export function svelteTemplateExpressions(text: string): TemplateExpression[] {
  const found: TemplateExpression[] = [];
  const visit = (value: unknown): void => {
    if (typeof value !== "object" || value === null) return;
    const node = value as AstNode;
    if (typeof node.type === "string" && !TEMPLATE_NODE.test(node.type)) {
      const { node: code, file, at } = parseTemplateCode(text.slice(node.start, node.end));
      found.push({ node: code, file, start: node.start, end: node.end, origin: node.start - at });
    } else {
      Object.values(value).forEach(visit);
    }
  };
  visit(parse(text, { modern: true }).fragment);
  return found.sort((a, b) => a.start - b.start);
}

/**
 * Every tree of code in a source: a `.ts` or `.js` file as one, a `.svelte` file as each script and
 * each template expression, so a script, a handler in markup and a module read alike.
 */
export function codeRoots(fileName: string, text: string): CodeRoot[] {
  if (!fileName.endsWith(".svelte")) {
    const file = parseTypeScript(fileName, text);
    return [{ node: file, file, origin: 0 }];
  }
  return [
    ...svelteScripts(text).map((script) => ({
      node: script.file,
      file: script.file,
      origin: script.codeStart,
    })),
    ...svelteTemplateExpressions(text).map(({ node, file, origin }) => ({ node, file, origin })),
  ];
}

/**
 * Calls `visit` on every node under each root, the root first, with the root it lies under. A visit
 * that returns `false` leaves the node's children unread.
 */
export function forEachCodeNode(
  roots: readonly CodeRoot[],
  visit: (node: ts.Node, root: CodeRoot) => void | false
): void {
  for (const root of roots) {
    const walk = (node: ts.Node): void => {
      if (visit(node, root) !== false) ts.forEachChild(node, walk);
    };
    walk(root.node);
  }
}

/** Every element or component of the template that is named `name`, in file order. */
export function svelteElements(text: string, name: string): SvelteElement[] {
  const found: SvelteElement[] = [];
  const visit = (value: unknown): void => {
    if (typeof value !== "object" || value === null) return;
    const node = value as AstNode;
    if ((node.type === "RegularElement" || node.type === "Component") && node.name === name) {
      const { nodes } = node.fragment as { nodes: unknown[] };
      found.push({ start: node.start, end: node.end, hasChildren: nodes.length > 0 });
    }
    Object.values(value).forEach(visit);
  };
  visit(parse(text, { modern: true }).fragment);
  return found.sort((a, b) => a.start - b.start);
}
