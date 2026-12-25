import { readFileSync } from "node:fs";
import { basename, join } from "node:path";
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

/** A name the app takes from a generated remote module; `ANY_NAME` stands for every name in it. */
export interface RemoteUse {
  /** The module, without extension: `grants.generated.remote`. */
  module: string;
  name: string;
  /** The binding the name is read through, for an import. */
  local?: string;
}

export const ANY_NAME = "*";

/** A generated module's name, from the specifier that reaches it. */
export const remoteModuleOf = (specifier: string) => basename(specifier).replace(/\.(js|ts)$/, "");

/** What each name the generated barrel exports is, in the module it comes from. */
export type RemoteBarrel = Map<string, { module: string; name: string }>;

const BARREL_SPECIFIER = /(?:^|\/)api\/generated(?:\/index(?:\.js)?)?$/;

function exportedNames(source: string): string[] {
  const file = parseTypeScript("module.ts", source);
  return file.statements.flatMap((statement) => {
    if (!ts.canHaveModifiers(statement)) return [];
    if (!ts.getModifiers(statement)?.some((m) => m.kind === ts.SyntaxKind.ExportKeyword)) return [];
    if (ts.isVariableStatement(statement)) {
      return statement.declarationList.declarations.flatMap((d) =>
        ts.isIdentifier(d.name) ? [d.name.text] : []
      );
    }
    return ts.isFunctionDeclaration(statement) && statement.name ? [statement.name.text] : [];
  });
}

/**
 * Reads the generated barrel's own exports, so a name imported through it resolves to the module it
 * comes from. `moduleSource` gives a generated module's text, for `export *`.
 */
export function parseBarrel(
  indexSource: string,
  moduleSource: (module: string) => string
): RemoteBarrel {
  const barrel: RemoteBarrel = new Map();
  for (const statement of parseTypeScript("index.ts", indexSource).statements) {
    if (!ts.isExportDeclaration(statement) || !statement.moduleSpecifier) continue;
    if (!ts.isStringLiteral(statement.moduleSpecifier)) continue;
    const module = remoteModuleOf(statement.moduleSpecifier.text);
    const clause = statement.exportClause;
    if (!clause) {
      for (const name of exportedNames(moduleSource(module))) barrel.set(name, { module, name });
    } else if (ts.isNamedExports(clause)) {
      for (const element of clause.elements) {
        barrel.set(element.name.text, {
          module,
          name: (element.propertyName ?? element.name).text,
        });
      }
    }
  }
  return barrel;
}

/** The barrel of a generated directory, read from its `index.ts`. */
export function readBarrel(generatedDir: string): RemoteBarrel {
  return parseBarrel(readFileSync(join(generatedDir, "index.ts"), "utf8"), (module) =>
    readFileSync(join(generatedDir, `${module}.ts`), "utf8")
  );
}

/** A namespace import of a generated module, or of the barrel when `module` is `undefined`. */
export interface RemoteNamespace {
  local: string;
  module: string | undefined;
}

/** What reading `name` off a namespace import takes: from its module, or through the barrel. */
export function namespaceRead(
  namespace: RemoteNamespace,
  name: string,
  barrel: RemoteBarrel
): RemoteUse | undefined {
  const origin =
    namespace.module === undefined ? barrel.get(name) : { module: namespace.module, name };
  return origin && { ...origin, local: namespace.local };
}

/**
 * The bindings a dynamic import is destructured into, as in `const { list } = await import("...")`,
 * or `undefined` when any other name of the module could be read too.
 */
function destructuredImport(
  call: ts.CallExpression
): { name: string; local?: string }[] | undefined {
  if (!ts.isAwaitExpression(call.parent)) return undefined;
  const declaration = call.parent.parent;
  if (!ts.isVariableDeclaration(declaration) || !ts.isObjectBindingPattern(declaration.name)) {
    return undefined;
  }
  const taken: { name: string; local?: string }[] = [];
  for (const { propertyName, name, dotDotDotToken } of declaration.name.elements) {
    const source = propertyName ?? name;
    if (dotDotDotToken || !ts.isIdentifier(source)) return undefined;
    taken.push({ name: source.text, local: ts.isIdentifier(name) ? name.text : undefined });
  }
  return taken;
}

/**
 * The names the code takes from generated remote modules, read from named, renamed, namespace and
 * dynamic imports, imports through the barrel, and `export ... from` re-exports. A type-only import
 * or export is not a use. A namespace import is returned in `namespaces`. A dynamic import that is
 * destructured is a use of the names it takes. Any other dynamic import, or `export *`, is a use of
 * every name in the module, or, of the barrel, in every module it names.
 */
export function remoteUses(
  roots: readonly CodeRoot[],
  barrel: RemoteBarrel
): { uses: RemoteUse[]; namespaces: RemoteNamespace[] } {
  const uses: RemoteUse[] = [];
  const namespaces: RemoteNamespace[] = [];
  const everyBarrelModule = () => {
    for (const module of new Set([...barrel.values()].map((origin) => origin.module))) {
      uses.push({ module, name: ANY_NAME });
    }
  };

  forEachCodeNode(roots, (node) => {
    if (
      ts.isCallExpression(node) &&
      node.expression.kind === ts.SyntaxKind.ImportKeyword &&
      node.arguments[0] &&
      ts.isStringLiteralLike(node.arguments[0])
    ) {
      const text = node.arguments[0].text;
      const viaBarrel = BARREL_SPECIFIER.test(text);
      if (!viaBarrel && !text.includes("generated.remote")) return;
      const module = remoteModuleOf(text);
      const taken = destructuredImport(node);
      if (taken) {
        for (const { name, local } of taken) {
          const origin = viaBarrel ? barrel.get(name) : { module, name };
          if (origin) uses.push({ ...origin, local });
        }
      } else if (viaBarrel) {
        everyBarrelModule();
      } else {
        uses.push({ module, name: ANY_NAME });
      }
      return;
    }

    const declaration =
      ts.isImportDeclaration(node) || ts.isExportDeclaration(node) ? node : undefined;
    const specifier = declaration?.moduleSpecifier;
    if (!declaration || !specifier || !ts.isStringLiteral(specifier)) return;
    const viaBarrel = BARREL_SPECIFIER.test(specifier.text);
    if (!viaBarrel && !specifier.text.includes("generated.remote")) return;
    const module = remoteModuleOf(specifier.text);

    if (ts.isExportDeclaration(declaration)) {
      if (declaration.isTypeOnly) return;
      const clause = declaration.exportClause;
      if (!clause) {
        if (viaBarrel) everyBarrelModule();
        else uses.push({ module, name: ANY_NAME });
      } else if (ts.isNamedExports(clause)) {
        for (const element of clause.elements) {
          if (element.isTypeOnly) continue;
          const name = (element.propertyName ?? element.name).text;
          const origin = viaBarrel ? barrel.get(name) : { module, name };
          if (origin) uses.push(origin);
        }
      }
      return;
    }

    const bindings = declaration.importClause?.namedBindings;
    if (!bindings || declaration.importClause?.isTypeOnly) return;
    if (ts.isNamespaceImport(bindings)) {
      namespaces.push({ local: bindings.name.text, module: viaBarrel ? undefined : module });
      return;
    }
    for (const element of bindings.elements) {
      if (element.isTypeOnly) continue;
      const name = (element.propertyName ?? element.name).text;
      const origin = viaBarrel ? barrel.get(name) : { module, name };
      if (origin) uses.push({ ...origin, local: element.name.text });
    }
  });

  return { uses, namespaces };
}
