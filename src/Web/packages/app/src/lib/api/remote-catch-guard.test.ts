import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { sourceFiles } from "../test-utils/source-files";
import {
  codeRoots,
  forEachCodeNode,
  readBarrel,
  remoteUses,
  type CodeRoot,
  type RemoteBarrel,
} from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * A `catch` around a generated remote call that never reads the reason throws it away and assigns
 * fixed copy in its place, so someone is told "please try again" about a duplicate name or a
 * validation failure that retrying cannot fix. `describeSubmitError` and `remoteErrorMessage` both
 * take that copy as their fallback, so converting a site never loses the wording it had.
 *
 * Binding nothing is one way; binding a name and never reading it is the same loss, and the one a
 * grep for `catch {` does not see. Reading it only in a `console` call beside fixed copy is the
 * third. All three are asked the same question here.
 *
 * Swallowing is sometimes right — a poll that runs again, an optimistic rollback that reports
 * itself by reappearing — and those say why in a comment on the first line of the catch. That is
 * all this asks for, and it is worth knowing the limits:
 *
 * - It reads the syntax tree, so a comment or a string holding a `catch`, an import or a call is not
 *   code. A destructured binding, `catch ({ status })`, is not asked.
 * - A comment satisfies it. It cannot tell a reason from an excuse; a site that keeps its fixed copy
 *   and adds a comment passes, and only review catches that.
 * - It sees calls to names imported from a `*.generated.remote` module, directly or through the
 *   generated barrel, plus `fresh()`, `.run()` and `.refresh()`. A remote call reached any other
 *   way is invisible.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));

let cachedBarrel: RemoteBarrel | undefined;
const barrel = () => (cachedBarrel ??= readBarrel(`${SRC}lib/api/generated`));

/** Names imported from a generated remote module, which a `try` may be awaiting. */
function remoteImports(roots: CodeRoot[]): string[] {
  const { uses, namespaces } = remoteUses(roots, barrel());
  return [
    ...new Set([
      ...uses.flatMap(({ local }) => (local ? [local] : [])),
      ...namespaces.map(({ local }) => local),
    ]),
  ];
}

const isCallOf = (node: ts.Node, names: readonly string[]) =>
  ts.isCallExpression(node) &&
  ts.isIdentifier(node.expression) &&
  names.includes(node.expression.text);

/** Whether `node` is the receiver or the callee of its parent, as in `name(...)` or `name.member`. */
const isUsedThrough = (node: ts.Node) =>
  (ts.isCallExpression(node.parent) && node.parent.expression === node) ||
  (ts.isPropertyAccessExpression(node.parent) && node.parent.expression === node);

function callsRemote(block: ts.Node, imported: readonly string[]): boolean {
  const visit = (node: ts.Node): boolean =>
    isCallOf(node, ["fresh"]) ||
    (ts.isCallExpression(node) &&
      ts.isPropertyAccessExpression(node.expression) &&
      ["run", "refresh"].includes(node.expression.name.text)) ||
    (ts.isIdentifier(node) && imported.includes(node.text) && isUsedThrough(node)) ||
    ts.forEachChild(node, (child) => visit(child) || undefined) === true;

  return visit(block);
}

/** Whether the catch body opens with a comment explaining the silence. */
function explainsItself(clause: ts.CatchClause): boolean {
  const scanner = ts.createScanner(
    ts.ScriptTarget.Latest,
    false,
    ts.LanguageVariant.Standard,
    clause.getSourceFile().text
  );
  scanner.resetTokenState(clause.block.statements.pos);

  let kind = scanner.scan();
  while (kind === ts.SyntaxKind.WhitespaceTrivia || kind === ts.SyntaxKind.NewLineTrivia) {
    kind = scanner.scan();
  }

  return (
    kind === ts.SyntaxKind.SingleLineCommentTrivia || kind === ts.SyntaxKind.MultiLineCommentTrivia
  );
}

const isConsoleCall = (node: ts.Node) =>
  ts.isCallExpression(node) &&
  ts.isPropertyAccessExpression(node.expression) &&
  ts.isIdentifier(node.expression.expression) &&
  node.expression.expression.text === "console";

const isMemberName = (node: ts.Node) =>
  (ts.isPropertyAccessExpression(node.parent) && node.parent.name === node) ||
  (ts.isPropertyAssignment(node.parent) && node.parent.name === node);

/**
 * Whether `name` is read under `node`, the arguments of a `console` call aside when
 * `ignoreConsole`.
 */
function reads(node: ts.Node, name: string, ignoreConsole: boolean): boolean {
  if (ignoreConsole && isConsoleCall(node)) return false;
  if (ts.isIdentifier(node)) return node.text === name && !isMemberName(node);
  return ts.forEachChild(node, (child) => reads(child, name, ignoreConsole) || undefined) === true;
}

/** Whether any string is written under `node`, the arguments of a `console` call aside. */
function writesString(node: ts.Node): boolean {
  if (isConsoleCall(node)) return false;
  if (
    ts.isStringLiteral(node) ||
    ts.isNoSubstitutionTemplateLiteral(node) ||
    ts.isTemplateExpression(node)
  ) {
    return true;
  }
  return ts.forEachChild(node, (child) => writesString(child) || undefined) === true;
}

/**
 * A binding the body never reads discards the reason exactly as a bare `catch` does, and costs a
 * grep for `catch {` nothing to miss. Both forms are held to the same rule below.
 */
function readsBinding(clause: ts.CatchClause, binding: string): boolean {
  return reads(clause.block, binding, false);
}

/**
 * A reason handed only to `console` reaches the developer, not the person who asked, so a body that
 * logs it and then shows a sentence of its own loses it as surely as one that never reads it. Any
 * string literal left once the `console` calls are gone counts as that sentence, which keeps a
 * quiet retry out of it. Limits: a sentence held in a constant is not seen, and a string used for
 * something other than display is.
 */
function onlyLogsReason(clause: ts.CatchClause, binding: string): boolean {
  return !reads(clause.block, binding, true) && writesString(clause.block);
}

interface Offence {
  file: string;
  line: number;
}

interface SourceFile {
  file: string;
  source: string;
}

let cachedSources: SourceFile[] | undefined;

/**
 * Every source file under `src/` with its text. Walking the tree and reading ~800 files
 * synchronously is the entire cost of this file; the matching below is milliseconds. So both guards
 * share one pass rather than each taking its own.
 */
function sources(): SourceFile[] {
  cachedSources ??= sourceFiles(SRC, {
    extensions: [".svelte", ".ts"],
    skip: ["generated", "test-stubs"],
  })
    .filter((path) => !path.endsWith(".test.ts"))
    .map((path) => ({
      file: relative(SRC, path).replaceAll("\\", "/"),
      source: readFileSync(path, "utf8"),
    }));

  return cachedSources;
}

const lineOf = (source: string, root: CodeRoot, node: ts.Node) =>
  source.slice(0, root.origin + node.getStart(root.file)).split("\n").length;

function offences(files: SourceFile[] = sources()): {
  found: Offence[];
  scanned: number;
} {
  const found: Offence[] = [];
  let scanned = 0;

  for (const { file, source } of files) {
    if (!source.includes("generated")) continue;
    const roots = codeRoots(file, source);
    const imported = remoteImports(roots);
    if (imported.length === 0) continue;
    scanned++;

    forEachCodeNode(roots, (node, root) => {
      if (!ts.isCatchClause(node)) return;
      const binding = node.variableDeclaration?.name;
      if (binding && !ts.isIdentifier(binding)) return;
      if (binding && readsBinding(node, binding.text) && !onlyLogsReason(node, binding.text))
        return;
      if (!callsRemote((node.parent as ts.TryStatement).tryBlock, imported)) return;
      if (explainsItself(node)) return;

      found.push({ file, line: lineOf(source, root, node) });
    });
  }

  return { found, scanned };
}

/**
 * Whether `node`, or the chain of binary right operands it ends, is the left side of a `??` or
 * `||`. `a || errorMessage(e) || "x"` groups as `(a || errorMessage(e)) || "x"`, so the call is the
 * right side of the inner operator.
 */
function isDefaulted(node: ts.Node): boolean {
  let child = node;
  while (ts.isBinaryExpression(child.parent) && child.parent.right === child) child = child.parent;
  const parent = child.parent;
  return (
    ts.isBinaryExpression(parent) &&
    parent.left === child &&
    (parent.operatorToken.kind === ts.SyntaxKind.QuestionQuestionToken ||
      parent.operatorToken.kind === ts.SyntaxKind.BarBarToken)
  );
}

/**
 * The other way a site loses the copy it chose: `errorMessage` is the raw accessor for
 * `body.message`, which reports what NSwag, SvelteKit or our own codegen synthesized as readily as
 * what the server wrote. A `??` on it therefore renders "An unexpected server error occurred."
 * exactly where the fallback beside it was meant to stand in. `describeSubmitError` and
 * `remoteErrorMessage` take that same sentence as their fallback and consult
 * `CLIENT_WRITTEN_REASONS` first.
 *
 * Reading the value for something other than display — matching it against a closed set of failure
 * codes, as `totp-errors` does — is not this shape and is not asked about.
 *
 * Limits: a value bound on one line and defaulted on the next, or defaulted through a ternary, is
 * not seen.
 */
function rawFallbacks(files: SourceFile[] = sources()): { found: Offence[]; scanned: number } {
  const found: Offence[] = [];

  for (const { file, source } of files) {
    if (!source.includes("errorMessage")) continue;

    forEachCodeNode(codeRoots(file, source), (node, root) => {
      if (!isCallOf(node, ["errorMessage"]) || !isDefaulted(node)) return;
      found.push({ file, line: lineOf(source, root, node) });
    });
  }

  return { found, scanned: files.length };
}

describe("fallbacks beside a remote call's reason", () => {
  it(
    "are reached through a helper that knows who wrote it",
    () => {
      const { found, scanned } = rawFallbacks();

      expect(scanned).toBeGreaterThan(400);
      expect(found).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("still recognises a raw fallback when it sees one", () => {
    const lossy = `oidcError = errorMessage(err) ?? "Failed to delete provider.";`;
    const nested = `shown = errorMessage(wrap(err, "a (b")) || "Failed.";`;

    expect(rawFallbacks([{ file: "a.ts", source: lossy }]).found).toHaveLength(1);
    expect(rawFallbacks([{ file: "a.ts", source: nested }]).found).toHaveLength(1);
  });

  it("recognises a raw fallback that is the right side of an earlier operand", () => {
    for (const source of [
      `shown = p || errorMessage(err) || "Failed.";`,
      `shown = a ?? errorMessage(err) ?? "Failed.";`,
      `shown = ok && errorMessage(err) || "Failed.";`,
    ]) {
      expect(rawFallbacks([{ file: "a.ts", source }]).found, source).toHaveLength(1);
    }
  });

  it("leaves a call that nothing defaults alone", () => {
    for (const source of [
      `shown = (ok && errorMessage(err)) || "Failed.";`,
      `shown = p || errorMessage(err);`,
      `shown = a ?? errorMessage(err);`,
    ]) {
      expect(rawFallbacks([{ file: "a.ts", source }]).found, source).toEqual([]);
    }
  });

  it("finds a raw fallback in a handler in markup, on its line", () => {
    const source = `<script lang="ts">let a;</script>\n<button onclick={() => (e = errorMessage(err) ?? "x")} />`;

    expect(rawFallbacks([{ file: "a.svelte", source }]).found).toEqual([
      { file: "a.svelte", line: 2 },
    ]);
  });

  it("leaves a read that is not a fallback alone", () => {
    const matching = `const body = errorMessage(err)?.trim();`;
    const wrapped = `return remoteErrorMessage(err, "Failed to load.");`;

    expect(rawFallbacks([{ file: "a.ts", source: matching }]).found).toEqual([]);
    expect(rawFallbacks([{ file: "a.ts", source: wrapped }]).found).toEqual([]);
  });

  it("does not count a fallback written in a comment or a string", () => {
    const comment = `// shown = errorMessage(err) ?? "x";\nconst a = 1;`;
    const string = `const code = 'errorMessage(err) ?? "x"';`;

    expect(rawFallbacks([{ file: "a.ts", source: comment }]).found).toEqual([]);
    expect(rawFallbacks([{ file: "a.ts", source: string }]).found).toEqual([]);
  });
});

const IMPORT = (name: string) =>
  `import { ${name} } from "#lib/api/generated/things.generated.remote.js";`;

const found = (source: string, file = "a.ts") => offences([{ file, source }]).found;

describe("catches around generated remote calls", () => {
  it(
    "bind the error, or say why they do not",
    () => {
      const { found, scanned } = offences();

      // An empty result is the pass condition, so a walk that read nothing — a
      // moved source root, a separator the filter did not expect — would pass
      // for the wrong reason. Assert it found files to judge.
      expect(scanned).toBeGreaterThan(20);
      expect(found).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("still recognises a discarded reason when it sees one", () => {
    const lossy = `
      ${IMPORT("createRole")}
      async function handle() {
        try {
          await createRole({ name });
        } catch {
          errorMessage = "Failed to create role. Please try again.";
        }
      }
    `;

    expect(found(lossy)).toEqual([{ file: "a.ts", line: 6 }]);
  });

  it("recognises a bound reason the body never reads", () => {
    const lossy = `
      ${IMPORT("revoke")}
      async function handle() {
        try {
          await revoke(id);
        } catch (err) {
          errorMessage = "Failed to sign out the session. Please try again.";
        }
      }
    `;

    expect(found(lossy)).toHaveLength(1);
  });

  it("reads a namespace import and a renamed import as the remote call", () => {
    const body = `async function h() { try { await %CALL%; } catch { msg = "Try again."; } }`;
    const namespace = `import * as roles from "./roles.generated.remote.js";\n${body.replace("%CALL%", "roles.create(1)")}`;
    const renamed = `import { create as make } from "./roles.generated.remote.js";\n${body.replace("%CALL%", "make(1)")}`;

    expect(found(namespace)).toHaveLength(1);
    expect(found(renamed)).toHaveLength(1);
  });

  it("reads the local names of a destructured dynamic import as the remote call", () => {
    const from = (pattern: string, call: string) => `
      async function h() {
        const ${pattern} = await import("./roles.generated.remote.js");
        try { await ${call}(1); } catch {}
      }`;

    expect(found(from("{ create: make }", "make"))).toHaveLength(1);
    expect(found(from("{ create }", "create"))).toHaveLength(1);
    // Taken under another name, `create` is no longer the remote call.
    expect(found(from("{ create: make }", "create"))).toEqual([]);
  });

  it("recognises a lossy catch in a handler in markup", () => {
    const source = `<script lang="ts">\n  ${IMPORT("revoke")}\n</script>\n<button onclick={async () => {\n  try { await revoke(id); } catch { msg = "Try again."; }\n}} />`;

    expect(found(source, "a.svelte")).toEqual([{ file: "a.svelte", line: 5 }]);
  });

  it("leaves a bound reason the body reads alone", () => {
    const routed = `
      ${IMPORT("revoke")}
      async function handle() {
        try {
          await revoke(id);
        } catch (err) {
          errorMessage = describeSubmitError(err, "Failed to sign out.");
        }
      }
    `;

    expect(found(routed)).toEqual([]);
  });

  it("does not read a property or a property name as the binding", () => {
    const lossy = (body: string) => `
      ${IMPORT("revoke")}
      async function handle() {
        try {
          await revoke(id);
        } catch (err) {
          ${body}
        }
      }
    `;

    expect(found(lossy('msg = state.err ?? "Try again.";'))).toHaveLength(1);
    expect(found(lossy('msg = { err: 1 }; other = "Try again.";'))).toHaveLength(1);
    expect(found(lossy('msg = { err }; other = "Try again.";'))).toEqual([]);
  });

  it("leaves a destructured binding alone", () => {
    const destructured = `
      ${IMPORT("revoke")}
      async function handle() {
        try {
          await revoke(id);
        } catch ({ status }) {
          errorMessage = "Try again.";
        }
      }
    `;

    expect(found(destructured)).toEqual([]);
  });

  it("recognises a reason that only reaches the console", () => {
    const lossy = `
      ${IMPORT("getTenants")}
      async function load() {
        try {
          tenants = await fresh(getTenants());
        } catch (err) {
          console.error("Failed to load tenants:", String(err));
          loadError = "Failed to load tenants.";
        }
      }
    `;

    expect(found(lossy)).toEqual([{ file: "a.ts", line: 6 }]);
  });

  it("reads a console call whose arguments nest and hold an unbalanced bracket", () => {
    const lossy = `
      ${IMPORT("getTenants")}
      async function load() {
        try {
          tenants = await fresh(getTenants());
        } catch (err) {
          console.error("Failed (to load:", wrap(String(err), (a) => a));
          loadError = "Failed to load tenants.";
        }
      }
    `;

    expect(found(lossy)).toHaveLength(1);
  });

  it("leaves a logged reason that is also shown alone", () => {
    const routed = `
      ${IMPORT("getTenants")}
      async function load() {
        try {
          tenants = await fresh(getTenants());
        } catch (err) {
          console.error("Failed to load tenants:", err);
          loadError = remoteErrorMessage(err, "Failed to load tenants.");
        }
      }
    `;

    expect(found(routed)).toEqual([]);
  });

  it("leaves a logged reason with no copy beside it alone", () => {
    const quiet = `
      ${IMPORT("getStatus")}
      async function poll() {
        try {
          await getStatus().refresh();
        } catch (err) {
          console.error("Failed to poll:", err);
          polling = false;
        }
      }
    `;

    expect(found(quiet)).toEqual([]);
  });

  it("passes a swallow that explains itself", () => {
    const deliberate = (comment: string) => `
      ${IMPORT("getStatus")}
      async function poll() {
        try {
          await getStatus().refresh();
        } catch {${comment}
        }
      }
    `;

    expect(found(deliberate("\n          // One failed poll says nothing."))).toEqual([]);
    expect(found(deliberate(" /* the next poll runs in two seconds */"))).toEqual([]);
    expect(found(deliberate(""))).toHaveLength(1);
  });

  it("ignores a catch that has nothing to do with a remote call", () => {
    const local = `
      ${IMPORT("getStatus")}
      function parse(raw: string) {
        try {
          return JSON.parse(raw);
        } catch {
          return null;
        }
      }
    `;

    expect(found(local)).toEqual([]);
  });

  it("does not count an import, a call, a binding read or a catch that sits in a comment or a string", () => {
    const lossy = (before: string, call: string, body: string) => `
      ${before}
      async function handle() {
        try {
          ${call}
        } catch (err) {
          ${body}
        }
      }
    `;
    const real = IMPORT("revoke");

    expect(found(lossy(`// ${real}`, "await revoke(id);", 'msg = "Try again.";'))).toEqual([]);
    expect(
      found(lossy(`const t = '${real}';`, "await revoke(id);", 'msg = "Try again.";'))
    ).toEqual([]);
    expect(
      found(lossy(real, '// await revoke(id);\n await other("revoke(id)");', 'msg = "x";'))
    ).toEqual([]);
    expect(found(lossy(real, "await revoke(id);", 'msg = "Failed: err"; // err'))).toHaveLength(1);
    expect(
      found(lossy(real, "await revoke(id);", 'console.error("err");\n msg = "Try again.";'))
    ).toHaveLength(1);
    expect(
      found(
        `${real}\n// } catch {\n// msg = "x";\nconst a = 'try { revoke(1) } catch { m = "x" }';`
      )
    ).toEqual([]);
  });
});
