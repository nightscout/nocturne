import { describe, expect, it } from "vitest";
import { existsSync, readFileSync } from "node:fs";
import { dirname, join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import * as stubs from "./remote-resource";
import { parseTypeScript } from "../test-utils/source-parse";
import { sourceFiles } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * A test stands in for a remote function with the shapes in `remote-resource.ts`, so a change to
 * what the framework hands back is mirrored once. In a file that mocks a `*.remote` module, a query
 * built by hand has to be kept in step in every file that wrote one. That is an object with a `get
 * current`, a `current` beside what a query also carries (`loading`, `error`, `ready`, `refresh`,
 * `then`, `set`), or, in the module's factory, a `current` a function hands back. Data with a
 * `current` field, a `$state({ current, error })` holder that no mock hands back, and the mock of a
 * module that answers no query are not queries. `contextResource` answers one, so its module counts
 * as a remote module. A query is also built by hand when a member only a query has (`refresh`,
 * `set`, `withOverride`) is put onto a value, by assignment or by `Object.assign`: a promise given
 * a `refresh` stands in for a query that `remoteQuery` or `deferredQuery` states in one call. A
 * query is also mocked wrongly when a member that the module declares with `query(...)` answers a
 * bare promise (an `async` function, `Promise.resolve(...)`, `mockResolvedValue`, a held promise):
 * a component calls `refresh` and reads `current` on it, which a promise lacks. A command or a form
 * is called for its promise, so those answer one. The module's own source says which a member is; a
 * module whose source is not on disk, as a generated one before the client is built, is not read.
 *
 * A `$app/navigation` mock spreads `importOriginal`, which is the stub in `app-navigation.ts`, and
 * overrides only what the test watches. A mock that lists its own exports breaks, with an ESM
 * import error, the day a component under test imports another one.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));
const SELF = "lib/test-stubs/remote-stubs-guard.test.ts";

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

/** The modules whose functions answer a query. */
const REMOTE_MODULE = /(\.remote|\/resource-context\.svelte)(\.js|\.ts)?$/;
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

/** The module a `vi.mock` or `vi.doMock` call names, as a string or as `import("...")`. */
function mockedModule(node: ts.Node): string | null {
  if (!ts.isCallExpression(node)) return null;
  const callee = node.expression;
  const isMock =
    ts.isPropertyAccessExpression(callee) &&
    ts.isIdentifier(callee.expression) &&
    callee.expression.text === "vi" &&
    (callee.name.text === "mock" || callee.name.text === "doMock");
  const specifier = node.arguments[0];
  if (!isMock || !specifier) return null;
  if (ts.isStringLiteralLike(specifier)) return specifier.text;
  if (
    ts.isCallExpression(specifier) &&
    specifier.expression.kind === ts.SyntaxKind.ImportKeyword &&
    ts.isStringLiteralLike(specifier.arguments[0])
  ) {
    return specifier.arguments[0].text;
  }
  return null;
}

function isFactory(node: ts.Node | undefined): node is Factory {
  return !!node && (ts.isArrowFunction(node) || ts.isFunctionExpression(node));
}

const unwrap = (node: ts.Expression): ts.Expression =>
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

function callsOriginal(expression: ts.Expression, original: string): boolean {
  const value = unwrap(expression);
  if (!ts.isAwaitExpression(value)) return false;
  const call = unwrap(value.expression);
  return (
    ts.isCallExpression(call) &&
    ts.isIdentifier(call.expression) &&
    call.expression.text === original
  );
}

/** True when the object the factory returns spreads what `importOriginal` gives. */
function spreadsImportOriginal(factory: Factory): boolean {
  const first = factory.parameters[0];
  if (!first || !ts.isIdentifier(first.name)) return false;
  const original = first.name.text;

  const held = new Set<string>();
  if (ts.isBlock(factory.body)) {
    for (const statement of factory.body.statements) {
      if (!ts.isVariableStatement(statement)) continue;
      for (const declaration of statement.declarationList.declarations) {
        if (
          ts.isIdentifier(declaration.name) &&
          declaration.initializer &&
          callsOriginal(declaration.initializer, original)
        ) {
          held.add(declaration.name.text);
        }
      }
    }
  }

  return returnedObjects(factory).some((object) =>
    object.properties.some((property) => {
      if (!ts.isSpreadAssignment(property)) return false;
      const spread = unwrap(property.expression);
      return callsOriginal(spread, original) || (ts.isIdentifier(spread) && held.has(spread.text));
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
function handBuiltQueries(file: ts.SourceFile): ts.ObjectLiteralExpression[] {
  const found: ts.ObjectLiteralExpression[] = [];
  const handedBack = namesHandedBack(file);
  const isHolder = (object: ts.ObjectLiteralExpression, inRemoteFactory: boolean): boolean => {
    const state = wrapped(object).parent;
    if (!isStateCall(state)) return false;
    if (inRemoteFactory && isAnswer(state)) return false;
    const variable = wrapped(state).parent;
    return !(
      ts.isVariableDeclaration(variable) &&
      ts.isIdentifier(variable.name) &&
      handedBack.has(variable.name.text)
    );
  };
  const walk = (node: ts.Node, inRemoteFactory: boolean): void => {
    const module = mockedModule(node);
    if (module !== null) {
      if (!REMOTE_MODULE.test(module)) return;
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
      const answered = inRemoteFactory && names.includes("current") && isAnswer(node);
      if ((getter || beside || answered) && !isHolder(node, inRemoteFactory)) found.push(node);
    }
    ts.forEachChild(node, (child) => walk(child, inRemoteFactory));
  };
  walk(file, false);
  return found;
}

/** A `vi.spyOn` call, which gives nothing a member: what it returns is kept for a later assertion. */
function isSpy(expression: ts.Expression): boolean {
  const call = unwrap(expression);
  return (
    ts.isCallExpression(call) &&
    ts.isPropertyAccessExpression(call.expression) &&
    ts.isIdentifier(call.expression.expression) &&
    call.expression.expression.text === "vi" &&
    call.expression.name.text === "spyOn"
  );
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

/**
 * The initialisers of every variable the file declares by a name: one name may be declared in many
 * scopes.
 */
function initialisers(file: ts.SourceFile): Map<string, ts.Expression[]> {
  const found = new Map<string, ts.Expression[]>();
  const walk = (node: ts.Node): void => {
    if (ts.isVariableDeclaration(node) && ts.isIdentifier(node.name) && node.initializer) {
      found.set(node.name.text, [...(found.get(node.name.text) ?? []), node.initializer]);
    }
    ts.forEachChild(node, walk);
  };
  walk(file);
  return found;
}

/** The object literals a declaration holds: the literal itself, or those a `vi.hoisted` returns. */
function heldLiterals(initialiser: ts.Expression): ts.ObjectLiteralExpression[] | null {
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
 * is a holder of plain values when every declaration of its name is an object literal, or a
 * `vi.hoisted` that returns one, with no spread, no `current` or `then`, and (for an assignment)
 * the member itself, and when no remote mock hands the name back.
 */
function queryMembersGiven(file: ts.SourceFile): ts.Node[] {
  const found: ts.Node[] = [];
  const declared = initialisers(file);
  const handedBack = namesHandedBack(file);
  const holder = (owner: ts.Expression, member: string | null): boolean => {
    const target = unwrap(owner);
    if (!ts.isIdentifier(target) || handedBack.has(target.text)) return false;
    const declarations = declared.get(target.text);
    return (
      declarations !== undefined &&
      declarations.every((declaration) => {
        const literals = heldLiterals(declaration);
        return literals !== null && literals.every((literal) => isPlainLiteral(literal, member));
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
  walk(file);
  return found;
}

/** A node a `mockReturnValue`, `mockResolvedValue` or `mockImplementation` call hands back by name. */
function isGivenToMock(expression: ts.Node): boolean {
  const node = wrapped(expression);
  const parent = node.parent;
  if (!parent) return false;
  const MOCK = /^mock(Return|Resolved)Value(Once)?$|^mockImplementation(Once)?$/;
  if (ts.isCallExpression(parent)) return MOCK.test(callerName(parent));
  const fn = ts.isReturnStatement(parent)
    ? ts.findAncestor(parent, ts.isFunctionLike)
    : ts.isArrowFunction(parent) && parent.body === node
      ? parent
      : undefined;
  return !!fn && ts.isCallExpression(fn.parent) && MOCK.test(callerName(fn.parent));
}

/**
 * The variables handed back by name: by the functions and mocks of a remote module's mock, and,
 * anywhere in the file, by a call that sets what a mock answers.
 */
function namesHandedBack(file: ts.SourceFile): Set<string> {
  const names = new Set<string>();
  const walk = (node: ts.Node, inRemoteFactory: boolean): void => {
    const module = mockedModule(node);
    const inside = module === null ? inRemoteFactory : REMOTE_MODULE.test(module);
    if (ts.isIdentifier(node) && ((inside && isAnswer(node)) || isGivenToMock(node))) {
      names.add(node.text);
    }
    ts.forEachChild(node, (child) => walk(child, inside));
  };
  walk(file, false);
  return names;
}

/** Callers whose function argument answers a value, not a query: every export of the shared stubs. */
const VALUE_CALLERS = new Set([...Object.keys(stubs), "hoisted"]);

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
function isAnswer(expression: ts.Node): boolean {
  const node = wrapped(expression);
  const parent = node.parent;
  if (!parent) return false;
  if (ts.isCallExpression(parent)) {
    return /^mock(Return|Resolved)Value(Once)?$/.test(callerName(parent));
  }
  const fn = ts.isReturnStatement(parent)
    ? ts.findAncestor(parent, ts.isFunctionLike)
    : ts.isArrowFunction(parent) && parent.body === node
      ? parent
      : undefined;
  if (!fn) return false;
  const call = fn.parent;
  return !(ts.isCallExpression(call) && VALUE_CALLERS.has(callerName(call)));
}

/** The file a specifier names: a path under `lib` or `routes` by its alias, or a relative one. */
function resolveModule(fileName: string, specifier: string): string | null {
  const base = specifier.startsWith("#lib/")
    ? join(SRC, "lib", specifier.slice("#lib/".length))
    : specifier.startsWith("#routes/")
      ? join(SRC, "routes", specifier.slice("#routes/".length))
      : specifier.startsWith(".")
        ? join(SRC, dirname(fileName), specifier)
        : null;
  return base && `${base.replace(/\.(js|ts)$/, "")}.ts`;
}

function moduleSource(fileName: string, specifier: string): string | null {
  const path = resolveModule(fileName, specifier);
  return path && existsSync(path) ? readFileSync(path, "utf8") : null;
}

const queryExportsCache = new Map<string, Set<string>>();

/** The exports a module declares as `query(...)` or `query.batch(...)`, not `command` or `form`. */
function queryExports(fileName: string, specifier: string): Set<string> {
  const text = moduleSource(fileName, specifier);
  if (text === null) return new Set();
  const cached = queryExportsCache.get(text);
  if (cached) return cached;
  const names = new Set<string>();
  const file = parseTypeScript("module.ts", text);
  for (const statement of file.statements) {
    if (
      !ts.isVariableStatement(statement) ||
      !statement.modifiers?.some((m) => m.kind === ts.SyntaxKind.ExportKeyword)
    ) {
      continue;
    }
    for (const declaration of statement.declarationList.declarations) {
      const init = declaration.initializer && unwrap(declaration.initializer);
      if (!init || !ts.isCallExpression(init) || !ts.isIdentifier(declaration.name)) continue;
      const callee = init.expression;
      if (
        (ts.isIdentifier(callee) && callee.text === "query") ||
        (ts.isPropertyAccessExpression(callee) &&
          ts.isIdentifier(callee.expression) &&
          callee.expression.text === "query")
      ) {
        names.add(declaration.name.text);
      }
    }
  }
  queryExportsCache.set(text, names);
  return names;
}

const PROMISE_MOCK = /^mockResolvedValue(Once)?$/;
const FUNCTION_MOCK = /^mockReturnValue(Once)?$|^mockImplementation(Once)?$/;
const PROMISE_MEMBERS = new Set(["then", "catch", "finally"]);

/**
 * True for an expression that is a promise: `Promise.resolve(...)`, `new Promise(...)`, a chain on
 * one, or a name or a member (`holder.next`) that the file declares or assigns as one.
 */
function isPromise(
  expression: ts.Expression,
  file: ts.SourceFile,
  seen = new Set<string>()
): boolean {
  const value = unwrap(expression);
  if (ts.isNewExpression(value)) {
    return ts.isIdentifier(value.expression) && value.expression.text === "Promise";
  }
  if (ts.isConditionalExpression(value)) {
    return isPromise(value.whenTrue, file, seen) || isPromise(value.whenFalse, file, seen);
  }
  if (ts.isCallExpression(value)) {
    const callee = value.expression;
    return (
      ts.isPropertyAccessExpression(callee) &&
      ((ts.isIdentifier(callee.expression) &&
        callee.expression.text === "Promise" &&
        ["resolve", "reject", "all", "allSettled", "race"].includes(callee.name.text)) ||
        (PROMISE_MEMBERS.has(callee.name.text) && isPromise(callee.expression, file, seen)))
    );
  }
  const reference = ts.isIdentifier(value)
    ? value.text
    : ts.isPropertyAccessExpression(value) && ts.isIdentifier(value.expression)
      ? `${value.expression.text}.${value.name.text}`
      : null;
  if (reference === null || seen.has(reference)) return false;
  seen.add(reference);
  return declarationsOf(reference, file).some((declared) => isPromise(declared, file, seen));
}

/**
 * Every expression the file gives a name or a `holder.member`: a declaration, a property of the
 * literal a declaration or a `vi.hoisted` holds, a binding taken from a `vi.hoisted` literal, or an
 * assignment.
 */
function declarationsOf(reference: string, file: ts.SourceFile): ts.Expression[] {
  const [name, member] = reference.split(".");
  const found: ts.Expression[] = [];
  const takeFrom = (initialiser: ts.Expression, property: string | undefined) => {
    for (const literal of heldLiterals(initialiser) ?? []) {
      for (const entry of literal.properties) {
        if (propertyName(entry) !== property) continue;
        if (ts.isPropertyAssignment(entry)) found.push(entry.initializer);
      }
    }
  };
  const walk = (node: ts.Node): void => {
    if (ts.isVariableDeclaration(node) && node.initializer) {
      if (ts.isIdentifier(node.name) && node.name.text === name) {
        if (member === undefined) found.push(node.initializer);
        else takeFrom(node.initializer, member);
      } else if (ts.isObjectBindingPattern(node.name) && member === undefined) {
        for (const element of node.name.elements) {
          const local = ts.isIdentifier(element.name) ? element.name.text : null;
          if (local === name)
            takeFrom(node.initializer, (element.propertyName ?? element.name).getText());
        }
      }
    } else if (
      ts.isBinaryExpression(node) &&
      node.operatorToken.kind === ts.SyntaxKind.EqualsToken
    ) {
      const target = unwrap(node.left);
      const assigned =
        member === undefined
          ? ts.isIdentifier(target) && target.text === name
          : ts.isPropertyAccessExpression(target) &&
            ts.isIdentifier(target.expression) &&
            target.expression.text === name &&
            target.name.text === member;
      if (assigned) found.push(node.right);
    }
    ts.forEachChild(node, walk);
  };
  walk(file);
  return found;
}

/** True for a function that is `async`, or that returns a promise. */
function answersPromise(fn: ts.Expression, file: ts.SourceFile): boolean {
  const value = unwrap(fn);
  if (!isFactory(value)) return false;
  if (value.modifiers?.some((m) => m.kind === ts.SyntaxKind.AsyncKeyword)) return true;
  if (!ts.isBlock(value.body)) return isPromise(value.body, file);
  let found = false;
  const walk = (node: ts.Node): void => {
    if (ts.isFunctionLike(node)) return;
    if (ts.isReturnStatement(node) && node.expression && isPromise(node.expression, file)) {
      found = true;
    }
    ts.forEachChild(node, walk);
  };
  walk(value.body);
  return found;
}

/** The `vi.fn` or `vi.mocked` call's argument, or the expression itself, with the mock stripped. */
function spyTarget(expression: ts.Expression): ts.Expression {
  const value = unwrap(expression);
  return ts.isCallExpression(value) &&
    ts.isPropertyAccessExpression(value.expression) &&
    ts.isIdentifier(value.expression.expression) &&
    value.expression.expression.text === "vi" &&
    value.expression.name.text === "mocked" &&
    value.arguments[0]
    ? unwrap(value.arguments[0])
    : value;
}

/**
 * True for a mocked member that answers a bare promise: an `async` function or one that returns a
 * promise, a `vi.fn` of one, or a spy given `mockResolvedValue`, or a promise or such a function by
 * `mockReturnValue` or `mockImplementation`. A name is read through what the file declares for it.
 */
function mockAnswersPromise(
  expression: ts.Expression,
  file: ts.SourceFile,
  seen = new Set<string>()
): boolean {
  const value = unwrap(expression);
  if (isFactory(value)) return answersPromise(value, file);
  if (ts.isIdentifier(value)) {
    if (seen.has(value.text)) return false;
    seen.add(value.text);
    return declarationsOf(value.text, file).some((declared) =>
      mockAnswersPromise(declared, file, seen)
    );
  }
  if (ts.isPropertyAccessExpression(value)) {
    const path = accessPath(value);
    if (path === null || path.split(".").length !== 2 || seen.has(path)) return false;
    seen.add(path);
    return declarationsOf(path, file).some((declared) => mockAnswersPromise(declared, file, seen));
  }
  if (!ts.isCallExpression(value)) return false;
  const callee = value.expression;
  const name = callerName(value);
  if (name === "fn") return !!value.arguments[0] && answersPromise(value.arguments[0], file);
  if (!ts.isPropertyAccessExpression(callee)) return false;
  if (PROMISE_MOCK.test(name)) return true;
  if (FUNCTION_MOCK.test(name)) {
    const given = value.arguments[0];
    return (
      (!!given && (isPromise(given, file) || answersPromise(given, file))) ||
      mockAnswersPromise(callee.expression, file, seen)
    );
  }
  return false;
}

/** A name or a chain of members, as `spy` or `mocks.x`. */
function accessPath(expression: ts.Expression): string | null {
  const value = unwrap(expression);
  if (ts.isIdentifier(value)) return value.text;
  if (!ts.isPropertyAccessExpression(value)) return null;
  const owner = accessPath(value.expression);
  return owner && `${owner}.${value.name.text}`;
}

/** The spy a member forwards to, as `(...args) => spy(...args)`, or names, as `state.spy`. */
function forwardedSpy(expression: ts.Expression): string | null {
  const value = unwrap(expression);
  if (!isFactory(value)) return ts.isPropertyAccessExpression(value) ? accessPath(value) : null;
  if (ts.isBlock(value.body)) return null;
  const call = unwrap(value.body);
  const callee = ts.isCallExpression(call) ? accessPath(call.expression) : null;
  return callee && !VALUE_CALLERS.has(callee) ? callee : null;
}

/**
 * The members of the remote mocks in a file that a query answers as a bare promise, by name or
 * member path: those the mock's factory lists, and the calls later given to a spy of one.
 */
function bareQueryAnswers(
  fileName: string,
  file: ts.SourceFile
): { found: ts.Node[]; generatedQueryMocks: number } {
  const found: ts.Node[] = [];
  const queries = new Set<string>();
  const mockedQueryModules = new Set<string>();
  const mockedQueryPaths = new Set<string>();
  const walkMocks = (node: ts.Node): void => {
    const module = mockedModule(node);
    if (module !== null && ts.isCallExpression(node)) {
      const factory = node.arguments[1];
      const read = REMOTE_MODULE.test(module) ? queryExports(fileName, module) : new Set<string>();
      if (read.size > 0) {
        mockedQueryModules.add(module);
        mockedQueryPaths.add(resolveModule(fileName, module) ?? module);
      }
      if (read.size > 0 && isFactory(factory)) {
        for (const object of returnedObjects(factory)) {
          for (const property of object.properties) {
            const name = propertyName(property);
            if (name === null || !read.has(name)) continue;
            queries.add(name);
            const forwarded =
              ts.isPropertyAssignment(property) && forwardedSpy(property.initializer);
            if (forwarded) queries.add(forwarded);
            const answers = ts.isMethodDeclaration(property)
              ? !!property.modifiers?.some((m) => m.kind === ts.SyntaxKind.AsyncKeyword)
              : ts.isShorthandPropertyAssignment(property)
                ? mockAnswersPromise(property.name, file)
                : ts.isPropertyAssignment(property) &&
                  mockAnswersPromise(property.initializer, file);
            if (answers) found.push(property);
          }
        }
      }
    }
    ts.forEachChild(node, walkMocks);
  };
  walkMocks(file);
  for (const statement of file.statements) {
    const named =
      ts.isImportDeclaration(statement) &&
      ts.isStringLiteralLike(statement.moduleSpecifier) &&
      mockedQueryPaths.has(
        resolveModule(fileName, statement.moduleSpecifier.text) ?? statement.moduleSpecifier.text
      ) &&
      statement.importClause?.namedBindings;
    if (!named || !ts.isNamedImports(named)) continue;
    for (const element of named.elements) {
      if (queries.has((element.propertyName ?? element.name).text)) queries.add(element.name.text);
    }
  }

  const walkCalls = (node: ts.Node): void => {
    if (ts.isCallExpression(node) && ts.isPropertyAccessExpression(node.expression)) {
      const spied = accessPath(spyTarget(node.expression.expression));
      const method = node.expression.name.text;
      const given = node.arguments[0];
      if (
        spied !== null &&
        queries.has(spied) &&
        given &&
        (PROMISE_MOCK.test(method) ||
          (FUNCTION_MOCK.test(method) && (isPromise(given, file) || answersPromise(given, file))))
      ) {
        found.push(node);
      }
    }
    ts.forEachChild(node, walkCalls);
  };
  walkCalls(file);
  return {
    found,
    generatedQueryMocks: [...mockedQueryModules].filter((module) => module.includes("/generated/"))
      .length,
  };
}

function scan(fileName: string, text: string, honourExemptions = true): Scan {
  const result: Scan = { navigationMocks: 0, remoteMocks: 0, generatedQueryMocks: 0, problems: [] };
  const file = parseTypeScript(fileName, text);

  const walk = (node: ts.Node): void => {
    const module = mockedModule(node);
    if (module !== null && ts.isCallExpression(node)) {
      const factory = node.arguments[1];
      if (module === "$app/navigation") {
        result.navigationMocks++;
        if (factory && !isFactory(factory) && !ts.isObjectLiteralExpression(factory)) {
          result.problems.push(
            `${fileName}: the $app/navigation mock has a factory this guard cannot read, write it inline`
          );
        } else if (isFactory(factory) && !spreadsImportOriginal(factory)) {
          result.problems.push(
            `${fileName}: the $app/navigation mock does not return an object that spreads importOriginal`
          );
        }
      } else if (REMOTE_MODULE.test(module)) {
        result.remoteMocks++;
      }
    }
    ts.forEachChild(node, walk);
  };
  walk(file);

  if (result.remoteMocks > 0) {
    for (const query of handBuiltQueries(file)) {
      const { line } = file.getLineAndCharacterOfPosition(query.getStart());
      result.problems.push(
        `${fileName}:${line + 1}: a query built by hand in a test that mocks a remote module, use remoteQuery from remote-resource`
      );
    }
    for (const given of queryMembersGiven(file)) {
      const { line } = file.getLineAndCharacterOfPosition(given.getStart());
      result.problems.push(
        `${fileName}:${line + 1}: a query member given to a value in a test that mocks a remote module, use remoteQuery, deferredQuery or pendingQuery from remote-resource`
      );
    }
    const bare = bareQueryAnswers(fileName, file);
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
      for (const file of sourceFiles(SRC, { extensions: [".test.ts"] })) {
        const name = relative(SRC, file).replaceAll("\\", "/");
        if (name === SELF || name in ALLOWED) continue;
        const found = scan(name, readFileSync(file, "utf8"));
        total.navigationMocks += found.navigationMocks;
        total.remoteMocks += found.remoteMocks;
        total.generatedQueryMocks += found.generatedQueryMocks;
        total.problems.push(...found.problems);
      }

      expect(total.navigationMocks).toBeGreaterThan(0);
      expect(total.remoteMocks).toBeGreaterThan(0);
      if (existsSync(join(SRC, "lib/api/generated")))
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

    it("flags each assignment to a name that one scope declares as a value", () => {
      const found = scan(
        "a.test.ts",
        `${REMOTE}
        function a() { const r = { refresh: null }; r.refresh = 1; }
        function b() { const r = Promise.resolve(1); r.refresh = () => {}; }`
      );
      expect(found.problems).toHaveLength(2);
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
            `vi.mock("./data.remote", () => ({ getY: () => ${stub}(() => ({ current: 1 })) }));`
          )
        ).toEqual([]);
      }
    );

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
          problemsOf(`${answering("vi.fn(() => remoteQuery(() => 1))")}\n${call}`)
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
          "a module whose source is not on disk",
          `vi.mock("#lib/api/missing.remote.js", () => ({ getChartData: async () => 1 }));`,
        ],
        [
          "a mock of a module that is not remote",
          `vi.mock("#lib/api/fresh-query.js", () => ({ getChartData: async () => 1 }));`,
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
        ["a specifier with no suffix", importing("#lib/api/chart-data.remote")],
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
        ["a specifier with no suffix", `${DISCORD}.remote`, "lib/a.test.ts"],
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

      it("reads a query from the module's own source, not from its name", () => {
        expect(queryExports("a.test.ts", "#lib/api/chart-data.remote.js")).toEqual(
          new Set(["getChartData"])
        );
        expect(queryExports("a.test.ts", "#lib/api/missing.remote.js")).toEqual(new Set());
        expect(queryExports("a.test.ts", "#lib/api/user-preferences.remote.js")).not.toContain(
          "updateDisplayPreferences"
        );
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
