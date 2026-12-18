import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { describe, expect, it } from "vitest";
import { packageSourceFiles } from "./test-utils/source-files";
import { codeRoots, forEachCodeNode } from "./test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "./test-utils/tree-scan";

const packages = fileURLToPath(new URL("../../../", import.meta.url));

const OWNED_STRING = /^nocturne:[a-z0-9-]+:[a-z0-9-]+$/;
const CONTEXT_CALLS = ["setContext", "getContext", "hasContext"];

/** The expression under any parentheses, `as`, `satisfies`, `!` and `<T>` wrapping it. */
function unwrapped(node: ts.Expression): ts.Expression {
  while (
    ts.isParenthesizedExpression(node) ||
    ts.isAsExpression(node) ||
    ts.isSatisfiesExpression(node) ||
    ts.isNonNullExpression(node) ||
    ts.isTypeAssertionExpression(node)
  ) {
    node = node.expression;
  }
  return node;
}

const isSymbolCall = (node: ts.Expression) =>
  ts.isCallExpression(node) &&
  ts.isIdentifier(node.expression) &&
  node.expression.text === "Symbol";

const isEmptyObject = (node: ts.Expression) =>
  ts.isObjectLiteralExpression(node) && node.properties.length === 0;

function makesIdentity(init: ts.Expression): boolean {
  return (
    isSymbolCall(init) ||
    isEmptyObject(init) ||
    (ts.isNewExpression(init) &&
      ts.isIdentifier(init.expression) &&
      init.expression.text === "Object")
  );
}

const isImportOf = (node: ts.Node, module: string, name: string): node is ts.ImportDeclaration =>
  ts.isImportDeclaration(node) &&
  ts.isStringLiteral(node.moduleSpecifier) &&
  node.moduleSpecifier.text === module &&
  !!node.importClause?.namedBindings &&
  ts.isNamedImports(node.importClause.namedBindings) &&
  node.importClause.namedBindings.elements.some(
    (entry) => (entry.propertyName ?? entry.name).text === name
  );

/**
 * Dev SSR can evaluate a module twice on a route's first request. A key made in the module (a
 * Symbol, an object, a runed Context, a svelte createContext) is then a different key in each copy,
 * so a reader from one copy misses the setter from the other. A namespaced string is the same key
 * in every copy.
 *
 * It reads the syntax tree: a call is a `setContext`, `getContext` or `hasContext` named bare, not
 * a method, and a key held in a name is the first `const`, `let` or `var` that declares the name.
 */
export function contextKeyOffences(fileName: string, text: string): string[] {
  const offences: string[] = [];
  const roots = codeRoots(fileName, text);
  const calls: { arg: ts.Expression; text: string }[] = [];
  const declarations = new Map<string, ts.Expression>();
  let runedContext: string | undefined;
  const newContext = new Set<string>();

  forEachCodeNode(roots, (node, { file }) => {
    if (isImportOf(node, "runed", "Context")) {
      const entry = (node.importClause!.namedBindings as ts.NamedImports).elements.find(
        (each) => (each.propertyName ?? each.name).text === "Context"
      )!;
      runedContext = entry.name.text;
    } else if (isImportOf(node, "svelte", "createContext")) {
      offences.push("svelte createContext");
    } else if (ts.isNewExpression(node) && ts.isIdentifier(node.expression)) {
      newContext.add(node.expression.text);
    } else if (
      ts.isCallExpression(node) &&
      ts.isIdentifier(node.expression) &&
      CONTEXT_CALLS.includes(node.expression.text) &&
      node.arguments.length > 0
    ) {
      calls.push({ arg: node.arguments[0], text: node.arguments[0].getText(file) });
    } else if (
      ts.isVariableDeclaration(node) &&
      ts.isIdentifier(node.name) &&
      node.initializer &&
      !declarations.has(node.name.text)
    ) {
      declarations.set(node.name.text, unwrapped(node.initializer));
    }
  });

  if (runedContext !== undefined && newContext.has(runedContext)) offences.push("runed Context");

  for (const { arg: raw, text: argText } of calls) {
    const arg = unwrapped(raw);
    if (isSymbolCall(arg) || isEmptyObject(arg)) {
      offences.push(`inline key ${argText}`);
    } else if (ts.isStringLiteral(arg) || ts.isNoSubstitutionTemplateLiteral(arg)) {
      if (!OWNED_STRING.test(arg.text)) offences.push(`unnamespaced key ${argText}`);
    } else if (ts.isTemplateExpression(arg)) {
      offences.push(`unnamespaced key ${argText}`);
    } else if (ts.isIdentifier(arg)) {
      const init = declarations.get(arg.text);
      if (init === undefined) continue;
      if (makesIdentity(init)) offences.push(`key ${arg.text} made in the module`);
      else if (ts.isStringLiteral(init) && !OWNED_STRING.test(init.text))
        offences.push(`unnamespaced key ${arg.text}`);
    }
  }

  return [...new Set(offences)];
}

function packageSources(): string[] {
  return packageSourceFiles(packages, {
    extensions: [".ts", ".svelte"],
    skip: ["generated"],
  }).filter((path) => !/\.test\./.test(path));
}

describe("context keys", () => {
  it(
    "are namespaced strings in every package",
    () => {
      const offenders = packageSources().flatMap((path) => {
        const found = contextKeyOffences(path, readFileSync(path, "utf8"));
        return found.length ? [`${path}: ${found.join(", ")}`] : [];
      });

      expect(offenders).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it.each([
    ["a module Symbol", 'const KEY = Symbol("a");\nsetContext(KEY, 1);', "made in the module"],
    [
      "a lower case Symbol",
      'const chartContextKey = Symbol("a");\ngetContext<X>(chartContextKey);',
      "made in the module",
    ],
    ["an inline Symbol", 'setContext(Symbol("a"), 1);', "inline key"],
    ["an object key", "const KEY = {};\nhasContext(KEY);", "made in the module"],
    [
      "a typed Symbol",
      'const KEY = Symbol("a") as symbol;\nsetContext(KEY, 1);',
      "made in the module",
    ],
    [
      "a runed Context",
      'import { Context } from "runed";\nconst c = new Context<X>("x");',
      "runed Context",
    ],
    ["a svelte createContext", 'import { createContext } from "svelte";', "svelte createContext"],
    ["a bare string", 'const KEY = "auth-store";\nsetContext(KEY, 1);', "unnamespaced"],
    [
      "a key declared after its call",
      'setContext(KEY, 1);\nconst KEY = "auth-store";',
      "unnamespaced",
    ],
    ["an inline bare string", 'getContext("toggleGroup");', "unnamespaced"],
    ["an inline template", "getContext(`nocturne:a:${b}`);", "unnamespaced"],
  ])("rejects %s", (_name, text, expected) => {
    expect(contextKeyOffences("a.ts", text).join()).toContain(expected);
  });

  it("rejects a key made in a Svelte script", () => {
    const text = `<script lang="ts">\n  const KEY = Symbol("a");\n  setContext(KEY, 1);\n</script>`;

    expect(contextKeyOffences("a.svelte", text).join()).toContain("made in the module");
  });

  it.each([
    ["a namespaced string", 'const KEY = "nocturne:app:thing";\nsetContext(KEY, 1);'],
    [
      "a namespaced string held as const",
      'const KEY = "nocturne:app:thing" as const;\nsetContext(KEY, 1);',
    ],
    ["a registry Symbol", 'setContext(Symbol.for("scn-sidebar"), 1);'],
    ["a Symbol with no context call", 'const IN_PROGRESS = Symbol("composing");'],
    ["a canvas context", 'canvas.getContext("2d");'],
    ["a runed Context that is never built", 'import { Context } from "runed";'],
    ["a Context that is not runed's", "const c = new Context();"],
  ])("accepts %s", (_name, text) => {
    expect(contextKeyOffences("a.ts", text)).toEqual([]);
  });

  it("does not count a pattern written in a comment or a string", () => {
    for (const text of [
      '// setContext(Symbol("a"), 1);',
      '/* getContext("toggleGroup"); */',
      "const note = 'setContext(Symbol(\"a\"), 1)';",
      '// import { createContext } from "svelte";',
      "const note = 'import { createContext } from \"svelte\"';",
      '// const KEY = Symbol("a");\nsetContext(KEY, 1);',
      "const note = 'const KEY = Symbol(\"a\")';\nsetContext(KEY, 1);",
      '// import { Context } from "runed";\n// new Context("x");',
    ]) {
      expect(contextKeyOffences("a.ts", text), text).toEqual([]);
    }
  });
});
