import { describe, expect, it } from "vitest";
import { readFileSync } from "node:fs";
import { join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { sourceFiles } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";
import { typeProgram, type ProgramFile, type TypeProgram } from "../test-utils/type-program";

/**
 * A test stands in for a remote function with the shapes in `remote-resource.ts`, so a change to
 * what the framework hands back is mirrored once. In a file that mocks a remote module, a query
 * built by hand has to be kept in step in every file that wrote one. That is an object with a `get
 * current`, a `current` beside what a query also carries (`loading`, `error`, `ready`, `refresh`,
 * `then`, `set`), or, in the module's factory, a `current` a function hands back. Data with a
 * `current` field, a `$state({ current, error })` holder that no mock hands back, and the mock of a
 * module that answers no query are not queries. A remote module is a `*.remote` module, the module
 * of `contextResource`, which answers one, or a module that re-exports from one. A query is also
 * built by hand when a member only a query has (`refresh`, `set`, `withOverride`) is put onto a
 * value, by assignment or by `Object.assign`: a promise given a `refresh` stands in for a query
 * that `remoteQuery` or `deferredQuery` states in one call. A query is also mocked wrongly when a
 * member that the module declares with `query(...)` answers a bare promise (an `async` function,
 * `Promise.resolve(...)`, `mockResolvedValue`, a held promise): a component calls `refresh` and
 * reads `current` on it, which a promise lacks. A command or a form is called for its promise, so
 * those answer one.
 *
 * Modules, members and names are what the type checker resolves them to (`type-program.ts`), not
 * how they are spelt: a mocked module through its specifier, a member through the module's
 * re-exports to its declaration, and a name in a test through its imports, aliases and hoisted
 * declarations. A module of the app that a mock names and that does not resolve fails the guard.
 *
 * A `$app/navigation` mock spreads `importOriginal`, which is the stub in `app-navigation.ts`, and
 * overrides only what the test watches. A mock that lists its own exports breaks, with an ESM
 * import error, the day a component under test imports another one.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));
const SELF = "lib/test-stubs/remote-stubs-guard.test.ts";
/** The shared stubs, whose function arguments answer a value, not a query. */
const STUBS = join(SRC, "lib/test-stubs/remote-resource.ts").replaceAll("\\", "/");

/** One entry per file: why it cannot follow the rule. */
const ALLOWED: Record<string, string> = {
  "lib/components/goals/goals-page.render.test.ts":
    "the test counts the reads its page awaits on the server, where reading `current` starts none; the shared stub starts the read on that access, as the browser does",
};

/**
 * Files that answer a query with a bare promise on purpose, read only by the bare-promise rule. A
 * `*.remote.test.ts` file needs no entry: it tests a remote function, which awaits the queries it
 * calls.
 */
const BARE_PROMISE_ALLOWED: Record<string, string> = {
  "routes/layout-load.test.ts": "the layout's load awaits the query it reads",
};
const TESTS_A_REMOTE_FUNCTION = /\.remote\.test\.ts$/;

/** The files whose functions answer a query. */
const REMOTE_MODULE = /(\.remote|\/resource-context\.svelte)\.(js|ts)$/;
/** What only a query carries, so that a value given one is a query built by hand. */
const QUERY_ONLY_MEMBERS = new Set(["refresh", "set", "withOverride"]);
/** A `current` beside one of these is a query, not a holder of a value. */
const QUERY_SIBLINGS = new Set(["loading", "error", "ready", "refresh", "then", "set"]);

interface Scan {
  navigationMocks: number;
  remoteMocks: number;
  /**
   * The mocked generated remote modules that declare at least one query: a count above 0 shows the
   * rule reads them.
   */
  generatedQueryMocks: number;
  problems: string[];
}

type Factory = ts.ArrowFunction | ts.FunctionExpression;

/** A function a value can be: one written inline, a hoisted declaration, or a method. */
type FunctionValue = Factory | ts.FunctionDeclaration | ts.MethodDeclaration;

interface Mock {
  specifier: ts.StringLiteralLike;
  factory: ts.Expression | undefined;
}

/** A scanned file, read through its program. */
interface Context {
  program: TypeProgram;
  file: ts.SourceFile;
  remote: Map<ts.StringLiteralLike, ts.SourceFile | null>;
  assigned?: Map<ts.Node, ts.Expression[]>;
  stubs?: Set<ts.Node>;
  exports?: Map<ts.SourceFile, ReadonlyMap<string, readonly ts.Declaration[]>>;
}

/** The exports of a module, read once for each scanned file. */
function exportsOf(
  context: Context,
  module: ts.SourceFile
): ReadonlyMap<string, readonly ts.Declaration[]> {
  context.exports ??= new Map();
  const known = context.exports.get(module);
  if (known) return known;
  const exports = context.program.exportsOf(module);
  context.exports.set(module, exports);
  return exports;
}

/** True for a call of `vi.<name>` for one of `names`. */
function isViCall(node: ts.Node, names: readonly string[]): node is ts.CallExpression {
  return (
    ts.isCallExpression(node) &&
    ts.isPropertyAccessExpression(node.expression) &&
    ts.isIdentifier(node.expression.expression) &&
    node.expression.expression.text === "vi" &&
    names.includes(node.expression.name.text)
  );
}

/** A `vi.mock` or `vi.doMock` call, with the module it names as a string or as `import("...")`. */
function mockOf(node: ts.Node): Mock | null {
  if (!isViCall(node, ["mock", "doMock"])) return null;
  const argument = node.arguments[0];
  if (!argument) return null;
  const specifier = ts.isStringLiteralLike(argument)
    ? argument
    : ts.isCallExpression(argument) &&
        argument.expression.kind === ts.SyntaxKind.ImportKeyword &&
        ts.isStringLiteralLike(argument.arguments[0])
      ? argument.arguments[0]
      : null;
  return specifier && { specifier, factory: node.arguments[1] };
}

/** The specifiers a file mocks, for the program to resolve as it resolves imports. */
function mockSpecifiers(file: ts.SourceFile): ts.StringLiteralLike[] {
  const found: ts.StringLiteralLike[] = [];
  const walk = (node: ts.Node): void => {
    const mock = mockOf(node);
    if (mock) found.push(mock.specifier);
    ts.forEachChild(node, walk);
  };
  walk(file);
  return found;
}

/** True for a remote module, or a module that re-exports a member of one. */
function isRemote(program: TypeProgram, module: ts.SourceFile | null): boolean {
  if (module === null) return false;
  if (REMOTE_MODULE.test(module.fileName)) return true;
  return [...program.exportsOf(module).values()].some((declarations) =>
    declarations.some((declaration) => REMOTE_MODULE.test(declaration.getSourceFile().fileName))
  );
}

/** The remote module a mock names, or null when it names another module. */
function remoteModuleOf(context: Context, mock: Mock): ts.SourceFile | null {
  if (!context.remote.has(mock.specifier)) {
    const module = context.program.moduleOf(mock.specifier);
    context.remote.set(mock.specifier, isRemote(context.program, module) ? module : null);
  }
  return context.remote.get(mock.specifier) ?? null;
}

function isFactory(node: ts.Node | undefined): node is Factory {
  return !!node && (ts.isArrowFunction(node) || ts.isFunctionExpression(node));
}

function isFunctionValue(node: ts.Node): node is FunctionValue {
  return isFactory(node) || ts.isFunctionDeclaration(node) || ts.isMethodDeclaration(node);
}

const unwrap = (node: ts.Node): ts.Node =>
  ts.isParenthesizedExpression(node) ||
  ts.isAsExpression(node) ||
  ts.isSatisfiesExpression(node) ||
  ts.isTypeAssertionExpression(node)
    ? unwrap(node.expression)
    : node;

/** The object literals a factory returns, not those of functions inside it. */
function returnedObjects(factory: Factory): ts.ObjectLiteralExpression[] {
  const found: ts.ObjectLiteralExpression[] = [];
  const take = (expression: ts.Expression | undefined) => {
    const value = expression && unwrap(expression);
    if (value && ts.isObjectLiteralExpression(value)) found.push(value);
  };
  if (!ts.isBlock(factory.body)) {
    take(factory.body);
    return found;
  }
  const walk = (node: ts.Node): void => {
    if (ts.isFunctionLike(node)) return;
    if (ts.isReturnStatement(node)) take(node.expression);
    ts.forEachChild(node, walk);
  };
  walk(factory.body);
  return found;
}

/** True for `await` of a call to the factory's `importOriginal` parameter, under any name. */
function callsOriginal(context: Context, expression: ts.Node, original: ts.Node): boolean {
  const value = unwrap(expression);
  if (!ts.isAwaitExpression(value)) return false;
  const call = unwrap(value.expression);
  return (
    ts.isCallExpression(call) &&
    ts.isIdentifier(call.expression) &&
    targetsOf(context, call.expression).includes(original)
  );
}

/** True when the object the factory returns spreads what `importOriginal` gives. */
function spreadsImportOriginal(context: Context, factory: Factory): boolean {
  const original = factory.parameters[0];
  if (!original || !ts.isIdentifier(original.name)) return false;

  const held = new Set<ts.Node>();
  if (ts.isBlock(factory.body)) {
    for (const statement of factory.body.statements) {
      if (!ts.isVariableStatement(statement)) continue;
      for (const declaration of statement.declarationList.declarations) {
        if (declaration.initializer && callsOriginal(context, declaration.initializer, original)) {
          held.add(declaration);
        }
      }
    }
  }

  return returnedObjects(factory).some((object) =>
    object.properties.some((property) => {
      if (!ts.isSpreadAssignment(property)) return false;
      const spread = unwrap(property.expression);
      return (
        callsOriginal(context, spread, original) ||
        (ts.isIdentifier(spread) && targetsOf(context, spread).some((target) => held.has(target)))
      );
    })
  );
}

function propertyName(property: ts.ObjectLiteralElementLike): string | null {
  if (ts.isShorthandPropertyAssignment(property)) return property.name.text;
  const name = property.name;
  return name && (ts.isIdentifier(name) || ts.isStringLiteral(name)) ? name.text : null;
}

/** True for a call to `$state` or `$state.raw`, which holds a value. */
function isStateCall(node: ts.Node): boolean {
  if (!ts.isCallExpression(node)) return false;
  const callee = node.expression;
  return (
    (ts.isIdentifier(callee) && callee.text === "$state") ||
    (ts.isPropertyAccessExpression(callee) &&
      ts.isIdentifier(callee.expression) &&
      callee.expression.text === "$state")
  );
}

/**
 * The object literals that stand in for a query. Inside a remote module's mock: a `current` that a
 * function or a mock hands back. Anywhere in the file: a `get current`, or a `current` beside what
 * a query also carries. The mock of a module that is not remote is not read, and a `current` held
 * in a variable or in `$state({ ... })` is a holder of a value, unless a remote mock hands the
 * state itself back.
 */
function handBuiltQueries(context: Context): ts.ObjectLiteralExpression[] {
  const found: ts.ObjectLiteralExpression[] = [];
  const handedBack = declarationsHandedBack(context);
  const isHolder = (object: ts.ObjectLiteralExpression, inRemoteFactory: boolean): boolean => {
    const state = wrapped(object).parent;
    if (!isStateCall(state)) return false;
    if (inRemoteFactory && isAnswer(context, state)) return false;
    return !handedBack.has(wrapped(state).parent);
  };
  const walk = (node: ts.Node, inRemoteFactory: boolean): void => {
    const mock = mockOf(node);
    if (mock) {
      if (!remoteModuleOf(context, mock)) return;
      ts.forEachChild(node, (child) => walk(child, true));
      return;
    }
    if (ts.isObjectLiteralExpression(node)) {
      const names = node.properties.map(propertyName);
      const getter = node.properties.some(
        (property) => ts.isGetAccessorDeclaration(property) && propertyName(property) === "current"
      );
      const beside =
        names.includes("current") && names.some((name) => QUERY_SIBLINGS.has(name ?? ""));
      const answered = inRemoteFactory && names.includes("current") && isAnswer(context, node);
      if ((getter || beside || answered) && !isHolder(node, inRemoteFactory)) found.push(node);
    }
    ts.forEachChild(node, (child) => walk(child, inRemoteFactory));
  };
  walk(context.file, false);
  return found;
}

/** A `vi.spyOn` call, which gives nothing a member: what it returns is kept for a later assertion. */
function isSpy(expression: ts.Expression): boolean {
  return isViCall(unwrap(expression), ["spyOn"]);
}

const ASSIGNMENTS = new Set([
  ts.SyntaxKind.EqualsToken,
  ts.SyntaxKind.QuestionQuestionEqualsToken,
  ts.SyntaxKind.BarBarEqualsToken,
]);

/** The member a target names, as `x.refresh` or `x["refresh"]`. */
function memberOf(target: ts.Expression): { owner: ts.Expression; name: string } | null {
  if (ts.isPropertyAccessExpression(target)) {
    return { owner: target.expression, name: target.name.text };
  }
  if (ts.isElementAccessExpression(target) && ts.isStringLiteralLike(target.argumentExpression)) {
    return { owner: target.expression, name: target.argumentExpression.text };
  }
  return null;
}

/** The object literals a declaration holds: the literal itself, or those a `vi.hoisted` returns. */
function heldLiterals(initialiser: ts.Node): ts.ObjectLiteralExpression[] | null {
  const value = unwrap(initialiser);
  if (ts.isObjectLiteralExpression(value)) return [value];
  if (!ts.isCallExpression(value) || callerName(value) !== "hoisted") return null;
  const factory = value.arguments[0];
  if (!isFactory(factory)) return null;
  const literals = returnedObjects(factory);
  return literals.length > 0 ? literals : null;
}

/** True for a literal of plain values: no spread, and no `current` or `then` that make it a query. */
function isPlainLiteral(literal: ts.ObjectLiteralExpression, member: string | null): boolean {
  const names = literal.properties.map(propertyName);
  return (
    literal.properties.every((property) => !ts.isSpreadAssignment(property)) &&
    !names.includes("current") &&
    !names.includes("then") &&
    (member === null || names.includes(member))
  );
}

/**
 * The assignments and `Object.assign` calls that give a value a member only a query has. A target
 * is a holder of plain values when every declaration it resolves to is an object literal, or a
 * `vi.hoisted` that returns one, with no spread, no `current` or `then`, and (for an assignment)
 * the member itself, and when no remote mock hands it back.
 */
function queryMembersGiven(context: Context): ts.Node[] {
  const found: ts.Node[] = [];
  const handedBack = declarationsHandedBack(context);
  const holder = (owner: ts.Expression, member: string | null): boolean => {
    const target = unwrap(owner);
    const declarations = ts.isIdentifier(target) ? targetsOf(context, target) : [];
    return (
      declarations.length > 0 &&
      declarations.every((declaration) => {
        const literals =
          !handedBack.has(declaration) &&
          ts.isVariableDeclaration(declaration) &&
          declaration.initializer &&
          heldLiterals(declaration.initializer);
        return !!literals && literals.every((literal) => isPlainLiteral(literal, member));
      })
    );
  };
  const walk = (node: ts.Node): void => {
    if (ts.isBinaryExpression(node) && ASSIGNMENTS.has(node.operatorToken.kind)) {
      const member = memberOf(node.left);
      if (
        member &&
        QUERY_ONLY_MEMBERS.has(member.name) &&
        !isSpy(node.right) &&
        !holder(member.owner, member.name)
      ) {
        found.push(node);
      }
    } else if (
      ts.isCallExpression(node) &&
      ts.isPropertyAccessExpression(node.expression) &&
      ts.isIdentifier(node.expression.expression) &&
      node.expression.expression.text === "Object" &&
      node.expression.name.text === "assign" &&
      node.arguments[0] &&
      !holder(node.arguments[0], null) &&
      node.arguments.slice(1).some((argument) => {
        const given = unwrap(argument);
        return (
          ts.isObjectLiteralExpression(given) &&
          given.properties.some((property) => QUERY_ONLY_MEMBERS.has(propertyName(property) ?? ""))
        );
      })
    ) {
      found.push(node);
    }
    ts.forEachChild(node, walk);
  };
  walk(context.file);
  return found;
}

/** A node a `mockReturnValue`, `mockResolvedValue` or `mockImplementation` call hands back by name. */
function isGivenToMock(expression: ts.Node): boolean {
  const node = wrapped(expression);
  const parent = node.parent;
  if (!parent) return false;
  const MOCK = /^mock(Return|Resolved)Value(Once)?$|^mockImplementation(Once)?$/;
  if (ts.isCallExpression(parent)) return MOCK.test(callerName(parent));
  const fn = handingFunction(node);
  return !!fn && ts.isCallExpression(fn.parent) && MOCK.test(callerName(fn.parent));
}

/** The function that hands a node back, by a `return` or as an arrow's body. */
function handingFunction(node: ts.Node): ts.Node | undefined {
  const parent = node.parent;
  return ts.isReturnStatement(parent)
    ? ts.findAncestor(parent, ts.isFunctionLike)
    : ts.isArrowFunction(parent) && parent.body === node
      ? parent
      : undefined;
}

/**
 * The declarations of the names handed back: by the functions and mocks of a remote module's mock,
 * and, anywhere in the file, by a call that sets what a mock answers.
 */
function declarationsHandedBack(context: Context): Set<ts.Node> {
  const declarations = new Set<ts.Node>();
  const walk = (node: ts.Node, inRemoteFactory: boolean): void => {
    const mock = mockOf(node);
    const inside = mock === null ? inRemoteFactory : remoteModuleOf(context, mock) !== null;
    if (ts.isIdentifier(node) && ((inside && isAnswer(context, node)) || isGivenToMock(node))) {
      for (const target of targetsOf(context, node)) declarations.add(target);
    }
    ts.forEachChild(node, (child) => walk(child, inside));
  };
  walk(context.file, false);
  return declarations;
}

/** True for a call whose function argument answers a value: a shared stub, or `vi.hoisted`. */
function answersValue(context: Context, call: ts.CallExpression): boolean {
  if (callerName(call) === "hoisted") return true;
  return targetsOf(context, call.expression).some((target) => {
    const file = target.getSourceFile();
    if (file.fileName !== STUBS) return false;
    context.stubs ??= new Set([...exportsOf(context, file).values()].flat());
    return context.stubs.has(target);
  });
}

function callerName(call: ts.CallExpression): string {
  const callee = call.expression;
  if (ts.isIdentifier(callee)) return callee.text;
  return ts.isPropertyAccessExpression(callee) ? callee.name.text : "";
}

/** The expression with the parentheses and casts around it. */
function wrapped(expression: ts.Node): ts.Node {
  let node = expression;
  while (
    ts.isParenthesizedExpression(node.parent) ||
    ts.isAsExpression(node.parent) ||
    ts.isSatisfiesExpression(node.parent) ||
    ts.isTypeAssertionExpression(node.parent)
  ) {
    node = node.parent;
  }
  return node;
}

/**
 * True for an expression a function hands back, or a mock hands back from a call such as
 * `mockReturnValue`, unless the function answers a value to the shared stubs or `vi.hoisted`.
 */
function isAnswer(context: Context, expression: ts.Node): boolean {
  const node = wrapped(expression);
  const parent = node.parent;
  if (!parent) return false;
  if (ts.isCallExpression(parent)) {
    return /^mock(Return|Resolved)Value(Once)?$/.test(callerName(parent));
  }
  const fn = handingFunction(node);
  if (!fn) return false;
  const call = fn.parent;
  return !(ts.isCallExpression(call) && answersValue(context, call));
}

/** True for a declaration the module makes with `query(...)` or `query.batch(...)` of `$app/server`. */
function isQueryDeclaration(context: Context, declaration: ts.Declaration): boolean {
  const init =
    ts.isVariableDeclaration(declaration) &&
    declaration.initializer &&
    unwrap(declaration.initializer);
  if (!init || !ts.isCallExpression(init)) return false;
  const callee = ts.isPropertyAccessExpression(init.expression)
    ? init.expression.expression
    : init.expression;
  const imported = ts.isIdentifier(callee) && context.program.importOf(callee);
  return !!imported && imported.module === "$app/server" && imported.name === "query";
}

/** The exports of a module that resolve to a query, not a `command` or a `form`. */
function queryExports(
  context: Context,
  module: ts.SourceFile
): Map<string, readonly ts.Declaration[]> {
  return new Map(
    [...context.program.exportsOf(module)].filter(([, declarations]) =>
      declarations.some((declaration) => isQueryDeclaration(context, declaration))
    )
  );
}

/**
 * The members named `name` of the object literals an expression holds: the literal itself, or those
 * a `vi.hoisted` returns.
 */
function membersNamed(expression: ts.Node, name: string): ts.ObjectLiteralElementLike[] {
  return (heldLiterals(expression) ?? []).flatMap((literal) =>
    literal.properties.filter((property) => propertyName(property) === name)
  );
}

/** The initialiser an object binding destructures, and the member the binding takes from it. */
function destructured(declaration: ts.Node): { from: ts.Expression; name: string } | null {
  if (
    !ts.isBindingElement(declaration) ||
    !ts.isObjectBindingPattern(declaration.parent) ||
    !ts.isVariableDeclaration(declaration.parent.parent) ||
    !declaration.parent.parent.initializer
  ) {
    return null;
  }
  return {
    from: declaration.parent.parent.initializer,
    name: (declaration.propertyName ?? declaration.name).getText(),
  };
}

/** The declarations of the export `name` of the module an `import("...")` gives, else null. */
function importedExport(
  context: Context,
  from: ts.Expression | undefined,
  name: string
): readonly ts.Node[] | null {
  const module = from && context.program.dynamicImportOf(unwrap(from));
  return module ? (exportsOf(context, module).get(name) ?? []) : null;
}

/** True for a member of a type, which holds no value. */
const isTypeMember = (node: ts.Node) => ts.isPropertySignature(node) || ts.isMethodSignature(node);

/**
 * The declarations a name or a chain of members resolves to: the variable, function, import or
 * binding a name binds to, and the export a binding or a member takes from `import("...")`. For
 * `holder.member`, the member the checker binds, unless it binds only to members of the holder's
 * type: then the member of the literal the holder's declaration holds, if it holds one.
 */
function targetsOf(context: Context, expression: ts.Node): readonly ts.Node[] {
  const value = unwrap(expression);
  if (ts.isIdentifier(value)) {
    return (context.program.declarationsOf(value) ?? []).flatMap((declaration) => {
      const binding = destructured(declaration);
      return (binding && importedExport(context, binding.from, binding.name)) ?? [declaration];
    });
  }
  if (!ts.isPropertyAccessExpression(value) || !ts.isIdentifier(value.name)) return [];
  const name = value.name.text;
  const bound = context.program.declarationsOf(value.name);
  if (bound && !bound.every(isTypeMember)) return bound;
  const held = targetsOf(context, value.expression).flatMap(
    (owner) =>
      (ts.isVariableDeclaration(owner) && importedExport(context, owner.initializer, name)) ||
      valuesOf(context, owner).flatMap((holder) => membersNamed(holder, name))
  );
  return held.length > 0 ? held : (bound ?? []);
}

/** What the file assigns with `=` to each declaration a target resolves to. */
function assignments(context: Context): Map<ts.Node, ts.Expression[]> {
  if (context.assigned) return context.assigned;
  const assigned = new Map<ts.Node, ts.Expression[]>();
  const walk = (node: ts.Node): void => {
    if (ts.isBinaryExpression(node) && node.operatorToken.kind === ts.SyntaxKind.EqualsToken) {
      for (const target of targetsOf(context, node.left)) {
        assigned.set(target, [...(assigned.get(target) ?? []), node.right]);
      }
    }
    ts.forEachChild(node, walk);
  };
  context.assigned = assigned;
  walk(context.file);
  return assigned;
}

/**
 * Every value a declaration gives its name: a variable's or a member's initialiser, the name a
 * shorthand member takes its value from, the function a declaration is, the member of a held
 * literal a destructured binding takes, and what the file assigns to it.
 */
function valuesOf(context: Context, declaration: ts.Node): ts.Node[] {
  const values: ts.Node[] = [];
  if (isFunctionValue(declaration)) values.push(declaration);
  else if (ts.isShorthandPropertyAssignment(declaration)) values.push(declaration.name);
  else if (
    (ts.isVariableDeclaration(declaration) || ts.isPropertyAssignment(declaration)) &&
    declaration.initializer
  ) {
    values.push(declaration.initializer);
  } else {
    const binding = destructured(declaration);
    for (const member of binding ? membersNamed(binding.from, binding.name) : []) {
      values.push(...valuesOf(context, member));
    }
  }
  values.push(...(assignments(context).get(declaration) ?? []));
  return values;
}

/** True for a name or a chain of members whose declarations give a value `test` accepts. */
function holdsValue(
  context: Context,
  expression: ts.Node,
  seen: Set<ts.Node>,
  test: (value: ts.Node) => boolean
): boolean {
  return targetsOf(context, expression).some((target) => {
    if (seen.has(target)) return false;
    seen.add(target);
    return valuesOf(context, target).some(test);
  });
}

const PROMISE_MOCK = /^mockResolvedValue(Once)?$/;
const FUNCTION_MOCK = /^mockReturnValue(Once)?$|^mockImplementation(Once)?$/;
const PROMISE_MEMBERS = new Set(["then", "catch", "finally"]);

/**
 * True for an expression that is a promise: `Promise.resolve(...)`, `new Promise(...)`, a chain on
 * one, or a name or a member (`holder.next`) declared or assigned as one.
 */
function isPromise(context: Context, expression: ts.Node, seen = new Set<ts.Node>()): boolean {
  const value = unwrap(expression);
  if (ts.isNewExpression(value)) {
    return ts.isIdentifier(value.expression) && value.expression.text === "Promise";
  }
  if (ts.isConditionalExpression(value)) {
    return isPromise(context, value.whenTrue, seen) || isPromise(context, value.whenFalse, seen);
  }
  if (ts.isCallExpression(value)) {
    const callee = value.expression;
    return (
      ts.isPropertyAccessExpression(callee) &&
      ((ts.isIdentifier(callee.expression) &&
        callee.expression.text === "Promise" &&
        ["resolve", "reject", "all", "allSettled", "race"].includes(callee.name.text)) ||
        (PROMISE_MEMBERS.has(callee.name.text) && isPromise(context, callee.expression, seen)))
    );
  }
  return holdsValue(context, value, seen, (held) => isPromise(context, held, seen));
}

/** True for a function that is `async`, or that returns a promise, or a name declared as one. */
function answersPromise(context: Context, fn: ts.Node, seen = new Set<ts.Node>()): boolean {
  const value = unwrap(fn);
  if (!isFunctionValue(value)) {
    return holdsValue(context, value, seen, (held) => answersPromise(context, held, seen));
  }
  if (value.modifiers?.some((m) => m.kind === ts.SyntaxKind.AsyncKeyword)) return true;
  if (!value.body) return false;
  if (!ts.isBlock(value.body)) return isPromise(context, value.body);
  let found = false;
  const walk = (node: ts.Node): void => {
    if (ts.isFunctionLike(node)) return;
    if (ts.isReturnStatement(node) && node.expression && isPromise(context, node.expression)) {
      found = true;
    }
    ts.forEachChild(node, walk);
  };
  walk(value.body);
  return found;
}

/** The `vi.fn` or `vi.mocked` call's argument, or the expression itself, with the mock stripped. */
function spyTarget(expression: ts.Expression): ts.Node {
  const value = unwrap(expression);
  return isViCall(value, ["mocked"]) && value.arguments[0] ? unwrap(value.arguments[0]) : value;
}

/**
 * True for a mocked member that answers a bare promise: an `async` function or one that returns a
 * promise, a `vi.fn` of one, or a spy given `mockResolvedValue`, or a promise or such a function by
 * `mockReturnValue` or `mockImplementation`. A name is read through what it is declared as.
 */
function mockAnswersPromise(
  context: Context,
  expression: ts.Node,
  seen = new Set<ts.Node>()
): boolean {
  const value = unwrap(expression);
  if (isFunctionValue(value)) return answersPromise(context, value);
  if (ts.isIdentifier(value) || ts.isPropertyAccessExpression(value)) {
    return holdsValue(context, value, seen, (held) => mockAnswersPromise(context, held, seen));
  }
  if (!ts.isCallExpression(value)) return false;
  const callee = value.expression;
  const name = callerName(value);
  if (name === "fn") return !!value.arguments[0] && answersPromise(context, value.arguments[0]);
  if (!ts.isPropertyAccessExpression(callee)) return false;
  if (PROMISE_MOCK.test(name)) return true;
  if (FUNCTION_MOCK.test(name)) {
    const given = value.arguments[0];
    return (
      (!!given && (isPromise(context, given) || answersPromise(context, given))) ||
      mockAnswersPromise(context, callee.expression, seen)
    );
  }
  return false;
}

/**
 * The spy a member stands for: the name or member it is, or the one it forwards to, as `(...args)
 * => spy(...args)`.
 */
function forwardedSpy(context: Context, expression: ts.Expression): ts.Expression | null {
  const value = unwrap(expression);
  if (ts.isIdentifier(value) || ts.isPropertyAccessExpression(value)) return value;
  if (!isFactory(value) || ts.isBlock(value.body)) return null;
  const call = unwrap(value.body);
  if (!ts.isCallExpression(call)) return null;
  return answersValue(context, call) ? null : call.expression;
}

/**
 * The members of the remote mocks in a file that a query answers as a bare promise: those the
 * mock's factory lists, and the calls later given to a spy of one, reached by any name that
 * resolves to the query or to the spy the factory gives it.
 */
function bareQueryAnswers(context: Context): { found: ts.Node[]; generatedQueryMocks: number } {
  const found: ts.Node[] = [];
  const queries = new Set<ts.Node>();
  const mockedQueryModules = new Set<ts.SourceFile>();
  const walkMocks = (node: ts.Node): void => {
    const mock = mockOf(node);
    const module = mock && remoteModuleOf(context, mock);
    const read = module ? queryExports(context, module) : new Map();
    if (module && read.size > 0) mockedQueryModules.add(module);
    const factory = mock?.factory;
    if (read.size > 0 && isFactory(factory)) {
      for (const object of returnedObjects(factory)) {
        for (const property of object.properties) {
          const declarations = read.get(propertyName(property) ?? "");
          if (!declarations) continue;
          for (const declaration of declarations) queries.add(declaration);
          const spy = ts.isShorthandPropertyAssignment(property)
            ? property.name
            : ts.isPropertyAssignment(property) && forwardedSpy(context, property.initializer);
          for (const target of spy ? targetsOf(context, spy) : []) queries.add(target);
          const answers = ts.isMethodDeclaration(property)
            ? !!property.modifiers?.some((m) => m.kind === ts.SyntaxKind.AsyncKeyword)
            : ts.isShorthandPropertyAssignment(property)
              ? mockAnswersPromise(context, property.name)
              : ts.isPropertyAssignment(property) &&
                mockAnswersPromise(context, property.initializer);
          if (answers) found.push(property);
        }
      }
    }
    ts.forEachChild(node, walkMocks);
  };
  walkMocks(context.file);

  const walkCalls = (node: ts.Node): void => {
    if (ts.isCallExpression(node) && ts.isPropertyAccessExpression(node.expression)) {
      const method = node.expression.name.text;
      const given = node.arguments[0];
      if (
        given &&
        (PROMISE_MOCK.test(method) ||
          (FUNCTION_MOCK.test(method) &&
            (isPromise(context, given) || answersPromise(context, given)))) &&
        targetsOf(context, spyTarget(node.expression.expression)).some((target) =>
          queries.has(target)
        )
      ) {
        found.push(node);
      }
    }
    ts.forEachChild(node, walkCalls);
  };
  if (queries.size > 0) walkCalls(context.file);
  return {
    found,
    generatedQueryMocks: [...mockedQueryModules].filter((module) =>
      module.fileName.includes("/lib/api/generated/")
    ).length,
  };
}

/** The scan of one file of `program`, named by its path under `src`. */
function scanFile(program: TypeProgram, fileName: string, honourExemptions = true): Scan {
  const result: Scan = { navigationMocks: 0, remoteMocks: 0, generatedQueryMocks: 0, problems: [] };
  const file = program.file(join(SRC, fileName));
  const context: Context = { program, file, remote: new Map() };

  const walk = (node: ts.Node): void => {
    const mock = mockOf(node);
    if (mock?.specifier.text === "$app/navigation") {
      result.navigationMocks++;
      const factory = mock.factory;
      if (factory && !isFactory(factory) && !ts.isObjectLiteralExpression(factory)) {
        result.problems.push(
          `${fileName}: the $app/navigation mock has a factory this guard cannot read, write it inline`
        );
      } else if (isFactory(factory) && !spreadsImportOriginal(context, factory)) {
        result.problems.push(
          `${fileName}: the $app/navigation mock does not return an object that spreads importOriginal`
        );
      }
    } else if (mock && remoteModuleOf(context, mock)) {
      result.remoteMocks++;
    }
    ts.forEachChild(node, walk);
  };
  walk(file);

  if (result.remoteMocks > 0) {
    for (const query of handBuiltQueries(context)) {
      const { line } = file.getLineAndCharacterOfPosition(query.getStart());
      result.problems.push(
        `${fileName}:${line + 1}: a query built by hand in a test that mocks a remote module, use remoteQuery from remote-resource`
      );
    }
    for (const given of queryMembersGiven(context)) {
      const { line } = file.getLineAndCharacterOfPosition(given.getStart());
      result.problems.push(
        `${fileName}:${line + 1}: a query member given to a value in a test that mocks a remote module, use remoteQuery, deferredQuery or pendingQuery from remote-resource`
      );
    }
    const bare = bareQueryAnswers(context);
    result.generatedQueryMocks = bare.generatedQueryMocks;
    const awaited =
      honourExemptions &&
      (TESTS_A_REMOTE_FUNCTION.test(fileName) || fileName in BARE_PROMISE_ALLOWED);
    for (const answer of awaited ? [] : bare.found) {
      const { line } = file.getLineAndCharacterOfPosition(answer.getStart());
      result.problems.push(
        `${fileName}:${line + 1}: a remote query answers a bare promise, use remoteQuery, deferredQuery or remoteQueryError from remote-resource`
      );
    }
  }
  return result;
}

const programFile = (fileName: string, text?: string): ProgramFile => ({
  path: join(SRC, fileName),
  text,
});

const QUERY_MODULE = (name: string, query = "query") =>
  `import { ${query === "query" ? "query" : `query as ${query}`} } from "$app/server";\nexport const ${name} = ${query}(() => 1);`;

/** The modules the self-tests name that the app has no file for. */
const FIXTURES: ProgramFile[] = [
  programFile("data.remote.ts", QUERY_MODULE("getY")),
  programFile("other.remote.ts", QUERY_MODULE("getY")),
  programFile("lib/data.remote.ts", QUERY_MODULE("getY")),
  programFile("lib/api/generated/x.generated.remote.ts", QUERY_MODULE("getX")),
  programFile("lib/api/other.remote.ts", QUERY_MODULE("getChartData")),
  programFile("lib/api/renamed.remote.ts", QUERY_MODULE("getZ", "read")),
  programFile(
    "lib/api/charts.ts",
    `export { getChartData as loadChart } from "./chart-data.remote.js";`
  ),
  programFile(
    "lib/chart-spies.ts",
    `import { vi } from "vitest";\nexport const spies = { chart: vi.fn(async () => 1) };`
  ),
  programFile("lib/fake-query.ts", `export { query } from "fake-server";`),
  programFile(
    "lib/api/faked.remote.ts",
    `import { query } from "../fake-query.js";\nexport const getF = query(() => 1);`
  ),
];

/** The scan of `text` as the file `fileName` under `src`, beside the fixtures. */
function scan(fileName: string, text: string, honourExemptions = true): Scan {
  const program = typeProgram([programFile(fileName, text), ...FIXTURES], mockSpecifiers);
  return scanFile(program, fileName, honourExemptions);
}

describe("remote and navigation stand-ins", () => {
  it(
    "come from the shared stubs in every test",
    () => {
      const total: Scan = {
        navigationMocks: 0,
        remoteMocks: 0,
        generatedQueryMocks: 0,
        problems: [],
      };
      const names = sourceFiles(SRC, { extensions: [".test.ts"] })
        .map((file) => relative(SRC, file).replaceAll("\\", "/"))
        .filter((name) => name !== SELF && !(name in ALLOWED));
      const program = typeProgram(
        names.map((name) => programFile(name)),
        mockSpecifiers
      );
      for (const name of names) {
        const found = scanFile(program, name);
        total.navigationMocks += found.navigationMocks;
        total.remoteMocks += found.remoteMocks;
        total.generatedQueryMocks += found.generatedQueryMocks;
        total.problems.push(...found.problems);
      }

      expect(total.navigationMocks).toBeGreaterThan(0);
      expect(total.remoteMocks).toBeGreaterThan(0);
      expect(total.generatedQueryMocks).toBeGreaterThan(0);
      expect(total.problems).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("names no file that no longer needs its entry", () => {
    for (const name of Object.keys(ALLOWED)) {
      const found = scan(name, readFileSync(join(SRC, name), "utf8"));
      expect(found.problems, name).not.toEqual([]);
    }
    for (const name of Object.keys(BARE_PROMISE_ALLOWED)) {
      const found = scan(name, readFileSync(join(SRC, name), "utf8"), false);
      expect(found.problems.join("\n"), name).toContain("answers a bare promise");
    }
  });

  describe("the scan", () => {
    const REMOTE = `vi.mock("#lib/api/generated/x.generated.remote.js", () => ({ getX: vi.fn() }));`;
    const problemsOf = (source: string) => scan("a.test.ts", source).problems;

    it.each([
      [
        "an inline factory",
        `vi.mock("$app/navigation", async (importOriginal) => ({
          ...(await importOriginal<typeof import("$app/navigation")>()),
          goto,
        }));`,
      ],
      [
        "a spread in two steps",
        `vi.mock("$app/navigation", async (importOriginal) => {
          const actual = await importOriginal<typeof import("$app/navigation")>();
          return { ...actual, goto };
        });`,
      ],
      ["no factory", `vi.mock("$app/navigation");`],
      ["spy options", `vi.mock("$app/navigation", { spy: true });`],
      [
        "a cast spread",
        `vi.mock("$app/navigation", async (importOriginal) => ({ ...(await importOriginal()), goto }) as never);`,
      ],
      [
        "a spread of a cast original",
        `vi.mock("$app/navigation", async (importOriginal) => ({ ...((await importOriginal()) as object), goto }));`,
      ],
      [
        "the original under another name",
        `vi.mock("$app/navigation", async (original) => ({ ...(await original()), goto }));`,
      ],
    ])("accepts a navigation mock with %s", (_name, source) => {
      const found = scan("a.test.ts", source);
      expect(found.navigationMocks).toBe(1);
      expect(found.problems).toEqual([]);
    });

    it.each([
      ["lists its own exports", `vi.mock("$app/navigation", () => ({ goto }));`],
      ["is the stub object itself", `vi.mock("$app/navigation", () => navigation);`],
      [
        "reads the original and drops it",
        `vi.mock("$app/navigation", async (importOriginal) => { await importOriginal(); return { goto }; });`,
      ],
      [
        "spreads the original into another object",
        `vi.mock("$app/navigation", async (importOriginal) => {
          const unused = { ...(await importOriginal()) };
          return { goto };
        });`,
      ],
      [
        "holds the original and spreads it into another object",
        `vi.mock("$app/navigation", async (importOriginal) => {
          const actual = await importOriginal();
          const unused = { ...actual };
          return { goto };
        });`,
      ],
      ["takes a factory made elsewhere", `vi.mock("$app/navigation", factory);`],
      [
        "takes a hoisted factory",
        `vi.mock("$app/navigation", vi.hoisted(() => () => ({ goto })));`,
      ],
      ["is mocked as a typed import", `vi.mock(import("$app/navigation"), () => ({ goto }));`],
      ["is mocked with doMock", `vi.doMock("$app/navigation", () => ({ goto }));`],
    ])("flags a navigation mock that %s", (_name, source) => {
      const found = scan("a.test.ts", source);
      expect(found.navigationMocks).toBe(1);
      expect(found.problems).toHaveLength(1);
    });

    it.each([
      [
        "in the factory",
        `vi.mock("./data.remote", () => ({ getY: () => ({ get current() { return 2; } }) }));`,
      ],
      [
        "in a hoisted object",
        `const q = vi.hoisted(() => ({ query: { get current() { return 1; } } }));
        vi.mock("./data.remote", () => ({ getY: () => q.query }));`,
      ],
      [
        "in a helper",
        `const query = (v) => ({ get current() { return v(); } });
        vi.mock("./data.remote", () => ({ getY: () => query(() => 1) }));`,
      ],
      [
        "in a spy declared outside the factory",
        `const getY = vi.fn(() => ({ get current() { return 1; } }));
        vi.mock("./data.remote.js", () => ({ getY: () => getY() }));`,
      ],
      [
        "as a plain object with its state",
        `vi.mock("./data.remote", () => ({ getY: () => ({ current: 1, loading: false }) }));`,
      ],
      [
        "as a plain object declared outside the factory",
        `const loaded = { current: 1, error: undefined, refresh: () => {} };
        vi.mock("./data.remote", () => ({ getY: () => loaded }));`,
      ],
      [
        "as a shorthand `current`",
        `const current = 1;
        vi.mock("./data.remote", () => ({ getY: () => ({ current, ready: true }) }));`,
      ],
    ])("flags a query built by hand %s", (_name, source) => {
      const found = scan("a.test.ts", source);
      expect(found.remoteMocks).toBe(1);
      expect(found.problems).toHaveLength(1);
    });

    it.each([
      [
        "a refresh assigned onto a promise",
        `const r = Promise.resolve(1);\nr.refresh = () => r.then(() => undefined);`,
      ],
      ["a set assigned onto a value", `const q = makeQuery();\nq.set = vi.fn();`],
      ["a set assigned onto an empty literal", `const q = {};\nq.set = vi.fn();`],
      [
        "a refresh on a literal handed to mockReturnValue outside a factory",
        `const q = { refresh: null, loading: false, error: undefined };\nq.refresh = vi.fn(async () => {});\ngetX.mockReturnValue(q);`,
      ],
      [
        "a refresh on a literal handed to a typed mockReturnValue",
        `const q = { refresh: null, loading: false };\nq.refresh = vi.fn();\nvi.mocked(getX).mockReturnValue(q as never);`,
      ],
      [
        "a refresh on a literal a mockImplementation returns",
        `const q = { refresh: null, loading: false };\nq.refresh = vi.fn();\ngetX.mockImplementation(() => q);`,
      ],
      [
        "a refresh on a hoisted literal handed to mockReturnValue",
        `const h = vi.hoisted(() => ({ refresh: null, loading: true }));\nh.refresh = vi.fn();\ngetX.mockReturnValue(h);`,
      ],
      [
        "an Object.assign onto a literal handed to mockResolvedValueOnce",
        `const q = { loading: false };\nObject.assign(q, { refresh: vi.fn() });\ngetX.mockResolvedValueOnce(q);`,
      ],
      ["a refresh assigned onto a spread literal", `const q = { ...base };\nq.refresh = () => {};`],
      [
        "a refresh assigned onto a literal with a then",
        `const q = { refresh: null, then: p.then.bind(p) };\nq.refresh = () => {};`,
      ],
      [
        "a refresh assigned onto a literal with a current, then handed back",
        `const q = { current: 1 };\nq.refresh = () => {};\ngetX.mockReturnValue(q);`,
      ],
      [
        "a refresh assigned onto a literal a remote mock hands back",
        `const q = { refresh: null };\nq.refresh = () => {};\nvi.mock("./other.remote", () => ({ getY: () => q }));`,
      ],
      ["a withOverride assigned onto a value", `q.withOverride = (update) => () => {};`],
      [
        "a refresh given by Object.assign",
        `const r = Object.assign(Promise.resolve(1), { refresh: () => Promise.resolve() });`,
      ],
      [
        "a member given by Object.assign after another object",
        `const r = Object.assign({}, base, { withOverride: () => () => {} });`,
      ],
      ["a refresh assigned by name", `const r = makeQuery();\nr["refresh"] = () => {};`],
      ["a refresh assigned when absent", `const r = makeQuery();\nr.refresh ??= () => {};`],
      [
        "a refresh given to a hoisted value that is not a holder",
        `const r = vi.hoisted(() => makeQuery());\nr.refresh = () => {};`,
      ],
    ])("flags %s in a file that mocks a remote module", (_name, source) => {
      const found = scan("a.test.ts", `${REMOTE}\n${source}`);
      expect(found.problems).toHaveLength(1);
      expect(found.problems[0]).toContain("a query member given to a value");
    });

    it("judges each assignment by the declaration its name resolves to", () => {
      const found = scan(
        "a.test.ts",
        `${REMOTE}
        function a() { const r = { refresh: null }; r.refresh = 1; }
        function b() { const r = Promise.resolve(1); r.refresh = () => {}; }`
      );
      expect(found.problems).toHaveLength(1);
      expect(found.problems[0]).toMatch(/^a\.test\.ts:3: a query member given to a value/);
    });

    it.each([
      ["a refresh assigned in a file that mocks no remote module", `q.refresh = () => {};`, false],
      [
        "a spy on refresh kept for an assertion",
        `history.refresh = vi.spyOn(query, "refresh");`,
        true,
      ],
      ["a call to refresh", `await query.refresh();`, true],
      ["a read of refresh", `const run = query.refresh;`, true],
      ["a member no query has", `r.reload = () => {};`, true],
      ["a comparison of refresh", `const same = a.refresh === b.refresh;`, true],
      ["an Object.assign of other members", `Object.assign(target, { retry: () => {} });`, true],
      ["an Object.assign naming no object", `Object.assign(target, source);`, true],
    ])("accepts %s", (_name, source, remote) => {
      expect(problemsOf(`${remote ? REMOTE : ""}\n${source}`)).toEqual([]);
    });

    it("reads a remote module named as a typed import or mocked with doMock", () => {
      expect(
        scan("a.test.ts", `vi.mock(import("./data.remote"), () => ({ q: { get current() {} } }));`)
          .problems
      ).toHaveLength(1);
      expect(
        scan("a.test.ts", `vi.doMock("./data.remote", () => ({ q: { get current() {} } }));`)
          .problems
      ).toHaveLength(1);
    });

    it("leaves a value holder and a getter in a file that mocks no remote module", () => {
      expect(
        problemsOf(`${REMOTE}
          const read = $state({ current: undefined });`)
      ).toEqual([]);
      expect(
        problemsOf(`vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
          tenantChartThresholds: () => ({ get current() { return 1; } }),
        }));`)
      ).toEqual([]);
    });

    it.each([
      [
        "a context resource",
        `vi.mock("#lib/hooks/resource-context.svelte.js", () => ({
          contextResource: () => ({ get current() { return 1; }, loading: false }),
        }));`,
      ],
      [
        "a state a remote mock hands back by name",
        `const q = $state({ current: undefined, loading: true });
        vi.mock("./data.remote", () => ({ getY: () => q }));`,
      ],
      [
        "a state a remote mock returns by name",
        `const q = $state({ current: undefined, loading: true } as Query);
        vi.mock("./data.remote", () => ({ getY: () => { return q as never; } }));`,
      ],
      [
        "a state a spy of a remote mock hands back",
        `const q = $state({ current: undefined, loading: true });
        vi.mock("./data.remote", () => ({ getY: vi.fn().mockReturnValue(q) }));`,
      ],
      [
        "a state a remote mock answers itself",
        `vi.mock("./data.remote", () => ({ getY: () => $state({ current: 1, loading: false }) }));`,
      ],
    ])("flags %s built by hand", (_name, source) => {
      expect(problemsOf(source)).toHaveLength(1);
    });

    it("flags a cast query in a remote factory", () => {
      expect(
        problemsOf(`vi.mock("./data.remote", () => ({ getY: () => ({ current: 1 }) as never }));`)
      ).toHaveLength(1);
    });

    it.each([
      ["a data helper", `${REMOTE}\nconst summaryFor = (mills) => ({ current: { mills } });`],
      ["rows of data", `${REMOTE}\nconst r = rows.map((n) => ({ current: n, target: 2 }));`],
      ["a resolved value", `${REMOTE}\nsave.mockResolvedValue({ current: 5 });`],
      [
        "a value read by remoteQuery",
        `${REMOTE}\nconst read = () => ({ current: 1 });\nconst q = remoteQuery(read);`,
      ],
      [
        "the mock of another module with a getter",
        `${REMOTE}\nvi.mock("svelte/motion", () => ({ prefersReducedMotion: { get current() { return true; } } }));`,
      ],
      [
        "a state holder",
        `${REMOTE}\nconst holder = $state({ current: undefined, error: undefined });`,
      ],
      [
        "a state holder remoteQuery reads from",
        `const holder = $state({ current: undefined, error: undefined });
        vi.mock("./data.remote", () => ({ getY: () => remoteQuery(() => holder.current, { error: () => holder.error }) }));`,
      ],
    ])("accepts %s in a file that mocks a remote module", (_name, source) => {
      expect(problemsOf(source)).toEqual([]);
    });

    it.each([
      ["an object literal", `const mocks = { refresh: null };\nmocks.refresh = vi.fn();`],
      [
        "a vi.hoisted holder",
        `const mocks = vi.hoisted(() => ({ refresh: null }));\nmocks.refresh = vi.fn();`,
      ],
      [
        "a vi.hoisted holder assigned by name",
        `const mocks = vi.hoisted(() => { return { set: null }; });\nmocks["set"] ??= vi.fn();`,
      ],
      [
        "Object.assign onto a holder",
        `const mocks = { a: 1 };\nObject.assign(mocks, { refresh: vi.fn() });`,
      ],
    ])("accepts a member given to %s", (_name, source) => {
      expect(problemsOf(`${REMOTE}\n${source}`)).toEqual([]);
    });

    it.each(["remoteQuery", "settlingQuery", "deferredQuery", "pendingQuery", "remoteQueryError"])(
      "reads a query from %s as a value, not a hand-built one",
      (stub) => {
        expect(
          problemsOf(
            `import { ${stub} } from "#lib/test-stubs/remote-resource.js";
            vi.mock("./data.remote", () => ({ getY: () => ${stub}(() => ({ current: 1 })) }));`
          )
        ).toEqual([]);
      }
    );

    it.each([
      [
        "under another name",
        `import { remoteQuery as rq } from "#lib/test-stubs/remote-resource.js";
        vi.mock("./data.remote", () => ({ getY: () => rq(() => ({ current: 1 })) }));`,
      ],
      [
        "as a member of a dynamic import",
        `vi.mock("./data.remote", async () => {
          const stubs = await import("#lib/test-stubs/remote-resource.js");
          return { getY: () => stubs.remoteQuery(() => ({ current: 1 })) };
        });`,
      ],
    ])("reads a query from a shared stub %s as a value", (_name, source) => {
      expect(problemsOf(source)).toEqual([]);
    });

    it("reads a function named as a shared stub but declared in the test as no stub", () => {
      expect(
        problemsOf(`const remoteQuery = (read) => read();
        vi.mock("./data.remote", () => ({ getY: () => remoteQuery(() => ({ current: 1 })) }));`)
      ).toHaveLength(1);
    });

    describe("a query that answers a bare promise", () => {
      const QUERY = `vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: ANSWER }));`;
      const answering = (answer: string) => QUERY.replace("ANSWER", answer);
      const DISCORD_DIR = "routes/(authenticated)/settings/integrations/discord";
      const DISCORD = `#${DISCORD_DIR}/discord`;
      const mixed = (command: string) =>
        `vi.mock("${DISCORD}.remote.js", () => ({ getDiscordConfig: vi.fn(), ${command} }));`;

      it.each([
        ["an async function", `vi.fn(async () => 1)`],
        ["a bare async function", `async () => 1`],
        ["Promise.resolve", `vi.fn(() => Promise.resolve(1))`],
        ["Promise.reject", `() => Promise.reject(new Error("no"))`],
        ["a new Promise", `() => new Promise(() => {})`],
        ["a promise returned from a block", `() => { return Promise.resolve(1); }`],
        ["a resolved spy", `vi.fn().mockResolvedValue(1)`],
        ["a spy given a promise", `vi.fn().mockReturnValue(Promise.resolve(1))`],
        ["a spy given an async implementation", `vi.fn().mockImplementation(async () => 1)`],
        ["a spy with a held promise", `vi.fn(() => held.next)`],
      ])("flags %s", (_name, answer) => {
        const found = problemsOf(
          `const held = { next: Promise.resolve(1) };\n${answering(answer)}`
        );
        expect(found).toHaveLength(1);
        expect(found[0]).toContain("answers a bare promise");
      });

      it("flags a hoisted spy and a promise a held member is assigned later", () => {
        const found = problemsOf(`const { getChartData } = vi.hoisted(() => ({
          getChartData: vi.fn(() => Promise.resolve(1)),
        }));
        vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData }));`);
        expect(found).toHaveLength(1);
        const held = problemsOf(`const holder = vi.hoisted(() => ({ next: null }));
        holder.next = new Promise(() => {});
        ${answering("vi.fn(() => holder.next)")}`);
        expect(held).toHaveLength(1);
      });

      it.each([
        [
          "a typed holder",
          `const held: { next: Promise<number> } = { next: Promise.resolve(1) };
          ${answering("vi.fn(() => held.next)")}`,
        ],
        [
          "a typed hoisted state",
          `type S = { x: () => Promise<number> };
          const state: S = vi.hoisted(() => ({ x: vi.fn(async () => 1) }));
          ${answering("state.x")}`,
        ],
      ])("flags a promise held by %s", (_name, source) => {
        const found = problemsOf(source);
        expect(found).toHaveLength(1);
        expect(found[0]).toContain("answers a bare promise");
      });

      it.each([
        ["a typed hoisted holder", `vi.hoisted(() => ({ x: vi.fn() }))`],
        ["a typed holder of no literal", `makeMocks()`],
      ])("links a spy held as a member of %s to what it is later given", (_name, held) => {
        const found = problemsOf(`type Spy = { mockResolvedValue(value: number): void };
          const mocks: { x: Spy } = ${held};
          ${answering("(...a) => mocks.x(...a)")}
          mocks.x.mockResolvedValue(1);`);
        expect(found).toHaveLength(1);
        expect(found[0]).toContain("answers a bare promise");
      });

      it.each([
        ["mockResolvedValue", `getChartData.mockResolvedValue(1);`],
        [
          "mockReturnValueOnce of a promise",
          `vi.mocked(getChartData).mockReturnValueOnce(Promise.reject(new Error("no")));`,
        ],
        [
          "mockImplementation of an async function",
          `getChartData.mockImplementation(async () => 1);`,
        ],
      ])("flags a spy later given %s", (_name, call) => {
        expect(
          problemsOf(
            `import { getChartData } from "#lib/api/chart-data.remote.js";\n${answering("vi.fn(() => remoteQuery(() => 1))")}\n${call}`
          )
        ).toHaveLength(1);
      });

      it.each([
        ["a query stub", `vi.fn(() => remoteQuery(() => 1))`],
        ["a deferred query", `() => deferredQuery().query`],
        ["a query error", `() => remoteQueryError(new Error("no"))`],
        ["a pending query", `vi.fn(() => pendingQuery())`],
        ["a bare spy", `vi.fn()`],
        ["a held query", `vi.fn(() => held.next)`],
      ])("accepts %s", (_name, answer) => {
        expect(
          problemsOf(`const held = { next: remoteQuery(() => 1) };\n${answering(answer)}`)
        ).toEqual([]);
      });

      it.each([
        ["an async spy", `vi.fn(async () => 1)`],
        ["a resolved spy", `vi.fn().mockResolvedValue(1)`],
      ])("flags a query named as a member of a hoisted object holding %s", (_name, held) => {
        const found = problemsOf(
          `const state = vi.hoisted(() => ({ getDiscordConfig: ${held} }));
          vi.mock("${DISCORD}.remote.js", () => ({ getDiscordConfig: state.getDiscordConfig }));`
        );
        expect(found).toHaveLength(1);
        expect(found[0]).toContain("answers a bare promise");
      });

      it.each([
        ["an async spy", `vi.fn(async () => 1)`],
        ["a resolved spy", `vi.fn().mockResolvedValue(1)`],
      ])("accepts a command named as a member of a hoisted object holding %s", (_name, held) => {
        expect(
          problemsOf(
            `const state = vi.hoisted(() => ({ initiateDiscordLink: ${held} }));
            ${mixed("initiateDiscordLink: state.initiateDiscordLink")}`
          )
        ).toEqual([]);
      });

      it("accepts a query named as a member of a hoisted object holding a query stub", () => {
        expect(
          problemsOf(
            `const state = vi.hoisted(() => ({ getDiscordConfig: vi.fn() }));
            vi.mock("${DISCORD}.remote.js", () => ({ getDiscordConfig: state.getDiscordConfig }));`
          )
        ).toEqual([]);
      });

      it.each([
        ["a command", mixed(`initiateDiscordLink: async () => 1`)],
        [
          "a member that is no export of the module",
          `vi.mock("#lib/api/chart-data.remote.js", () => ({ other: async () => 1 }));`,
        ],
        [
          "a mock of a module that is not remote",
          `vi.mock("#lib/api/fresh-query.js", () => ({ getChartData: async () => 1 }));`,
        ],
        [
          "a member made by a query of a module other than $app/server",
          `vi.mock("#lib/api/faked.remote.js", () => ({ getF: async () => 1 }));`,
        ],
      ])("accepts %s", (_name, source) => {
        expect(problemsOf(source)).toEqual([]);
      });

      it.each([
        [
          "an aliased import",
          `import { getChartData as load } from "#lib/api/chart-data.remote.js";
          ${'vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: vi.fn(() => remoteQuery(() => 1)) }));'}
          vi.mocked(load).mockResolvedValueOnce(1);`,
        ],
        [
          "a spy under another name",
          `const spy = vi.fn();
          vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: (...a) => spy(...a) }));
          spy.mockResolvedValue(1);`,
        ],
        [
          "a spy held as a member and called through it",
          `const mocks = vi.hoisted(() => ({ x: vi.fn() }));
          vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: (...a) => mocks.x(...a) }));
          mocks.x.mockResolvedValue(1);`,
        ],
        [
          "a spy held as a member and named directly",
          `const state = vi.hoisted(() => ({ x: vi.fn() }));
          vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: state.x }));
          vi.mocked(state.x).mockResolvedValue(1);`,
        ],
      ])("flags a promise given through %s", (_name, source) => {
        expect(problemsOf(source)).toHaveLength(1);
      });

      const MOCKED = `vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: vi.fn() }));`;
      const GIVEN = `vi.mocked(load).mockResolvedValue(1);`;
      const importing = (specifier: string, mock = MOCKED) =>
        `import { getChartData as load } from "${specifier}";\n${mock}\n${GIVEN}`;

      it.each([
        [
          "a namespace import",
          `import * as remote from "#lib/api/chart-data.remote.js";\n${MOCKED}\nvi.mocked(remote.getChartData).mockResolvedValue(1);`,
        ],
        ["a relative specifier", importing("./api/chart-data.remote.js")],
        ["a relative specifier with no suffix", importing("./api/chart-data.remote")],
        [
          "a relative mock and an alias import",
          importing(
            "#lib/api/chart-data.remote.js",
            MOCKED.replace("#lib/api/chart-data.remote.js", "./api/chart-data.remote")
          ),
        ],
      ])("links an import with %s to the mocked query", (_name, source) => {
        const found = scan("lib/a.test.ts", source).problems;
        expect(found).toHaveLength(1);
        expect(found[0]).toContain("answers a bare promise");
      });

      it("keeps an import of another module apart from the mocked query", () => {
        expect(scan("lib/a.test.ts", importing("./api/other.remote.js")).problems).toEqual([]);
      });

      it.each([
        [
          "dynamic import destructured",
          `const { getChartData } = await import("#lib/api/chart-data.remote.js");
          vi.mocked(getChartData).mockResolvedValue(1);`,
        ],
        [
          "dynamic import destructured under another name",
          `const { getChartData: load } = await import("#lib/api/chart-data.remote.js");
          vi.mocked(load).mockResolvedValue(1);`,
        ],
        [
          "namespace dynamic import",
          `const mod = await import("#lib/api/chart-data.remote.js");
          vi.mocked(mod.getChartData).mockResolvedValue(1);`,
        ],
      ])("links a query taken by %s to the mocked query", (_name, given) => {
        const found = problemsOf(`${MOCKED}\n${given}`);
        expect(found).toHaveLength(1);
        expect(found[0]).toContain("answers a bare promise");
      });

      it("keeps a query taken by a dynamic import of another module apart from the mocked query", () => {
        expect(
          problemsOf(`${MOCKED}
          const { getChartData } = await import("#lib/api/other.remote.js");
          vi.mocked(getChartData).mockResolvedValue(1);`)
        ).toEqual([]);
      });

      it.each([
        ["an alias specifier", `${DISCORD}.remote.js`, "lib/a.test.ts"],
        ["a relative specifier", "./discord.remote.js", `${DISCORD_DIR}/a.test.ts`],
      ])(
        "accepts a command given a promise through an import with %s",
        (_name, specifier, file) => {
          expect(
            scan(
              file,
              `import { initiateDiscordLink as save } from "${specifier}";
            ${mixed("initiateDiscordLink: vi.fn()")}
            vi.mocked(save).mockResolvedValue(1);`
            ).problems
          ).toEqual([]);
        }
      );

      it.each([
        [
          "a spy called through a member",
          `const mocks = vi.hoisted(() => ({ x: vi.fn() }));
          ${mixed("initiateDiscordLink: (...a) => mocks.x(...a)")}
          mocks.x.mockResolvedValue(1);`,
        ],
        [
          "a spy named as a member",
          `const state = vi.hoisted(() => ({ x: vi.fn() }));
          ${mixed("initiateDiscordLink: state.x")}
          state.x.mockResolvedValue(1);`,
        ],
      ])("accepts a command given a promise through %s", (_name, source) => {
        expect(problemsOf(source)).toEqual([]);
      });

      it("exempts a test of a remote function, and only from this rule", () => {
        const source = `vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: async () => 1 }));`;
        expect(scan("lib/a.remote.test.ts", source).problems).toEqual([]);
        expect(scan("lib/a.test.ts", source).problems).toHaveLength(1);
        expect(
          scan(
            "lib/a.remote.test.ts",
            `${source}\nvi.mock("./data.remote", () => ({ getY: () => ({ current: 1, loading: false }) }));`
          ).problems
        ).toHaveLength(1);
      });

      const queryNames = (specifier: string) => {
        const program = typeProgram(
          [programFile("a.test.ts", `vi.mock("${specifier}");`), ...FIXTURES],
          mockSpecifiers
        );
        const file = program.file(join(SRC, "a.test.ts"));
        const context: Context = { program, file, remote: new Map() };
        const mock = mockOf((file.statements[0] as ts.ExpressionStatement).expression);
        const module = mock && program.moduleOf(mock.specifier);
        return module ? new Set(queryExports(context, module).keys()) : null;
      };

      it("reads a query from the declaration the module's export resolves to", () => {
        expect(queryNames("#lib/api/chart-data.remote.js")).toEqual(new Set(["getChartData"]));
        expect(queryNames("#lib/api/user-preferences.remote.js")).not.toContain(
          "updateDisplayPreferences"
        );
        expect(queryNames("#lib/api/renamed.remote.js")).toEqual(new Set(["getZ"]));
        expect(queryNames("#lib/api/charts.js")).toEqual(new Set(["loadChart"]));
        expect(queryNames("#routes/(unauthenticated)/setup/setup.remote.js")).toContain(
          "validateSetupSlug"
        );
      });

      it("fails, naming it, on a mock of a module of the app that does not resolve", () => {
        expect(() =>
          scan(
            "a.test.ts",
            `vi.mock("#lib/api/missing.remote.js", () => ({ getChartData: async () => 1 }));`
          )
        ).toThrow(
          /"#lib\/api\/missing\.remote\.js" names a module of the app that does not resolve/
        );
        expect(() => queryNames("./missing.remote")).toThrow(/does not resolve/);
      });

      it("fails, naming it, on an import of a mocked query that does not bind", () => {
        expect(() =>
          scan(
            "a.test.ts",
            `import { getChartDta as load } from "#lib/api/chart-data.remote.js";
            vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: vi.fn() }));
            vi.mocked(load).mockResolvedValue(1);`
          )
        ).toThrow(/"getChartDta" is not an export of "#lib\/api\/chart-data\.remote\.js"/);
      });

      const SETUP = "#routes/(unauthenticated)/setup/setup.remote.js";
      const TENANTS = "#lib/api/generated/myTenants.generated.remote.js";

      it.each([
        [
          "a member the module re-exports from another",
          `vi.mock("${SETUP}", () => ({ validateSetupSlug: async () => 1 }));`,
        ],
        [
          "a member of a module that only re-exports a query",
          `vi.mock("#lib/api/charts.js", () => ({ loadChart: vi.fn().mockResolvedValue(1) }));`,
        ],
        [
          "a query its module makes with query under another name",
          `vi.mock("#lib/api/renamed.remote.js", () => ({ getZ: async () => 1 }));`,
        ],
        [
          "an aliased import through a re-export",
          `import { validateSetupSlug as check } from "${SETUP}";
          vi.mock("${TENANTS}", () => ({ validateSlug: vi.fn() }));
          vi.mocked(check).mockResolvedValue(1);`,
        ],
        [
          "an aliased import of a module that only re-exports the query",
          `import { loadChart as load } from "#lib/api/charts.js";
          vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: vi.fn() }));
          vi.mocked(load).mockResolvedValue(1);`,
        ],
        [
          "a hoisted helper",
          `vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: vi.fn(load) }));
          async function load() { return 1; }`,
        ],
        [
          "a hoisted helper named directly",
          `vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: load }));
          function load() { return Promise.resolve(1); }`,
        ],
        [
          "a spy held two members deep",
          `const state = vi.hoisted(() => ({ chart: { x: vi.fn(async () => 1) } }));
          vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: state.chart.x }));`,
        ],
        [
          "a spy held as a member of another module",
          `import { spies } from "#lib/chart-spies.js";
          vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: spies.chart }));`,
        ],
        [
          "a spy named directly and given a promise later",
          `const spy = vi.fn();
          vi.mock("#lib/api/chart-data.remote.js", () => ({ getChartData: spy }));
          spy.mockResolvedValue(1);`,
        ],
      ])("flags a bare promise given through %s", (_name, source) => {
        const found = scan("lib/a.test.ts", source).problems;
        expect(found).toHaveLength(1);
        expect(found[0]).toContain("answers a bare promise");
      });

      it.each([
        [
          "a module that only re-exports a query",
          `vi.mock("#lib/api/charts.js", () => ({ loadChart: () => ({ current: 1 }) }));`,
        ],
        [
          "a typed import of a module that only re-exports a query",
          `vi.mock(import("#lib/api/charts.js"), () => ({ loadChart: () => ({ current: 1 }) }));`,
        ],
      ])("flags a query built by hand in the mock of %s", (_name, source) => {
        const found = scan("lib/a.test.ts", source).problems;
        expect(found).toHaveLength(1);
        expect(found[0]).toContain("a query built by hand");
      });

      it("keeps a command its module re-exports apart from the queries", () => {
        expect(
          scan(
            "lib/a.test.ts",
            `vi.mock("${SETUP}", () => ({ setupTenant: async () => 1, validateSetupSlug: vi.fn() }));`
          ).problems
        ).toEqual([]);
      });
    });

    it("accepts a query from the shared stubs", () => {
      expect(
        problemsOf(`vi.mock("#lib/api/generated/x.generated.remote.js", async () => {
          const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
          return { getX: () => remoteQuery(() => 1, { loading: () => false }) };
        });`)
      ).toEqual([]);
    });
  });
});
