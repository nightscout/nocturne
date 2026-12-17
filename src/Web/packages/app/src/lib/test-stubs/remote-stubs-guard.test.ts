import { describe, expect, it } from "vitest";
import { readFileSync } from "node:fs";
import { join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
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
 * as a remote module.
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

/** The modules whose functions answer a query. */
const REMOTE_MODULE = /(\.remote|\/resource-context\.svelte)(\.js|\.ts)?$/;
/** A `current` beside one of these is a query, not a holder of a value. */
const QUERY_SIBLINGS = new Set(["loading", "error", "ready", "refresh", "then", "set"]);

interface Scan {
  navigationMocks: number;
  remoteMocks: number;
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

/** The variables the functions and mocks of a remote module's mock hand back by name. */
function namesHandedBack(file: ts.SourceFile): Set<string> {
  const names = new Set<string>();
  const walk = (node: ts.Node, inRemoteFactory: boolean): void => {
    const module = mockedModule(node);
    const inside = module === null ? inRemoteFactory : REMOTE_MODULE.test(module);
    if (inside && ts.isIdentifier(node) && isAnswer(node)) names.add(node.text);
    ts.forEachChild(node, (child) => walk(child, inside));
  };
  walk(file, false);
  return names;
}

/** Callers whose function argument answers a value, not a query. */
const VALUE_CALLERS = new Set([
  "remoteQuery",
  "contextQuery",
  "remoteCommand",
  "createQueryResource",
  "hoisted",
]);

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

function scan(fileName: string, text: string): Scan {
  const result: Scan = { navigationMocks: 0, remoteMocks: 0, problems: [] };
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
  }
  return result;
}

describe("remote and navigation stand-ins", () => {
  it(
    "come from the shared stubs in every test",
    () => {
      const total: Scan = { navigationMocks: 0, remoteMocks: 0, problems: [] };
      for (const file of sourceFiles(SRC, { extensions: [".test.ts"] })) {
        const name = relative(SRC, file).replaceAll("\\", "/");
        if (name === SELF || name in ALLOWED) continue;
        const found = scan(name, readFileSync(file, "utf8"));
        total.navigationMocks += found.navigationMocks;
        total.remoteMocks += found.remoteMocks;
        total.problems.push(...found.problems);
      }

      expect(total.navigationMocks).toBeGreaterThan(0);
      expect(total.remoteMocks).toBeGreaterThan(0);
      expect(total.problems).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("names no file that no longer needs its entry", () => {
    for (const name of Object.keys(ALLOWED)) {
      const found = scan(name, readFileSync(join(SRC, name), "utf8"));
      expect(found.problems, name).not.toEqual([]);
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
