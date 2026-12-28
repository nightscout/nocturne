import { describe, expect, it } from "vitest";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { typeProgram, type ProgramFile, type References } from "./type-program";

const SRC = fileURLToPath(new URL("../..", import.meta.url));
const path = (name: string) => join(SRC, name).replaceAll("\\", "/");
const at = (name: string, text?: string): ProgramFile => ({ path: join(SRC, name), text });
const TREE_SCAN = "lib/test-utils/tree-scan.ts";

const REMOTE = at(
  "lib/tp/data.remote.ts",
  `import { query as read } from "$app/server";
export const getData = read(() => 1);
export default nowhere;
read;`
);
const BARREL = at(
  "lib/tp/barrel.ts",
  `export { getData as loadData } from "./data.remote.js";
export * from "../tq/more.js";
export { query } from "$app/server";`
);
const MORE = at("lib/tq/more.ts", `export const more = 1;`);
const BROKEN = at("lib/tp/broken.ts", `export { absent } from "../tq/more.js";`);
const SCRIPT = at("lib/tp/script.ts", `const alone = 1;`);
const TEST = at(
  "lib/tp/a.test.ts",
  `import { loadData as load, more, query as fromBarrel } from "#lib/tp/barrel.js";
import { getData } from "./data.remote";
import * as data from "./data.remote.ts";
import fallback from "./data.remote.js";
import { z } from "zod";
import * as kit from "$app/server";
import Card from "./Card.svelte";
import { lost } from "#lib/tp/nope.js";
import { gone } from "./nope";
import { absent } from "./data.remote.js";
import { client } from "@nocturne/api-client";
import "../../app.js";
import { config } from "../../../vite.config.ts";
import { other } from "unknown-package.js";
const holder = { member: load };
let local;
({ local = more } = {});
({ load });
holder.member; data.getData;
load; getData; fallback; z; kit; Card; other; client; config; nowhere; undefined; fromBarrel;
lost;
gone;
absent;
mock("#lib/test-utils/tree-scan.js");
mock("$app/navigation");
function f() { return arguments; }
const dynamic = await import("./barrel.js");
const parenthesised = (await (import("./data.remote.js")));
const pending = import("../tq/more.js");
const pkg = await import("zod");
const called = await f("./barrel.js");
const computed = await import(name);
const empty = await import();
const lostDynamic = await import("./gone-too.js");`
);
const FILES = [TEST, REMOTE, BARREL, MORE, BROKEN, SCRIPT];

/** The `mock("...")` arguments of a file, standing in for a guard's references. */
const mocks: References = (file) =>
  file.statements.flatMap((statement) => {
    const call = ts.isExpressionStatement(statement) && statement.expression;
    return call && ts.isCallExpression(call) && ts.isStringLiteral(call.arguments[0])
      ? [call.arguments[0]]
      : [];
  });

function nodes<T extends ts.Node>(file: ts.SourceFile, test: (node: ts.Node) => node is T): T[] {
  const found: T[] = [];
  const walk = (node: ts.Node): void => {
    if (test(node)) found.push(node);
    ts.forEachChild(node, walk);
  };
  walk(file);
  return found;
}

/** The last identifier of the file spelt `name`: its use, after its import or declaration. */
const use = (file: ts.SourceFile, name: string) =>
  nodes(file, ts.isIdentifier)
    .filter((node) => node.text === name)
    .at(-1) as ts.Identifier;

const literal = (file: ts.SourceFile, text: string) =>
  nodes(file, ts.isStringLiteral).find((node) => node.text === text) as ts.StringLiteral;

const program = typeProgram(FILES, mocks);
const test = program.file(TEST.path);
const remote = program.file(REMOTE.path);
const getData = program
  .exportsOf(remote)
  .get("getData")
  ?.find((declaration) => ts.isVariableDeclaration(declaration));

describe("typeProgram", () => {
  it("reads the declaration a module exports", () => {
    expect(getData?.getText()).toBe("getData = read(() => 1)");
    expect(getData?.getSourceFile().fileName).toBe(path("lib/tp/data.remote.ts"));
  });

  it.each([
    ["an aliased import through a re-export", "load"],
    ["an import with no suffix", "getData"],
  ])("binds %s to the declaration", (_name, name) => {
    expect(program.declarationsOf(use(test, name))).toEqual([getData]);
  });

  it("binds a member of a namespace import and of a literal", () => {
    const [member, namespaced] = nodes(test, ts.isPropertyAccessExpression).map(
      (access) => access.name as ts.Identifier
    );
    expect(program.declarationsOf(namespaced)).toEqual([getData]);
    expect(program.declarationsOf(member)?.map((declaration) => declaration.getText())).toEqual([
      "member: load",
    ]);
  });

  it("binds a shorthand property to the value it takes, and its default to its own name", () => {
    const [withDefault, shorthand] = nodes(test, ts.isShorthandPropertyAssignment);
    expect(program.declarationsOf(shorthand.name)).toEqual([getData]);
    const more = program.declarationsOf(withDefault.objectAssignmentInitializer as ts.Identifier);
    expect(more?.map((declaration) => declaration.getText())).toEqual(["more = 1"]);
    expect(more?.[0].getSourceFile().fileName).toBe(path("lib/tq/more.ts"));
  });

  it.each([
    "fallback",
    "z",
    "kit",
    "Card",
    "other",
    "client",
    "config",
    "nowhere",
    "undefined",
    "arguments",
    "fromBarrel",
  ])("binds %s, declared outside the program or nowhere, to nothing", (name) => {
    expect(program.declarationsOf(use(test, name))).toBeNull();
  });

  it.each([
    ["lost", 8, "#lib/tp/nope.js"],
    ["gone", 9, "./nope"],
  ])("fails on %s, imported from a module of the app that does not resolve", (name, line, from) => {
    expect(() => program.declarationsOf(use(test, name))).toThrow(
      `${path("lib/tp/a.test.ts")}:${line}: "${from}" names a module of the app that does not resolve`
    );
  });

  it("fails on a name its module of the app does not export, naming the use", () => {
    expect(() => program.declarationsOf(use(test, "absent"))).toThrow(
      `${path("lib/tp/a.test.ts")}:23: "absent" is not an export of "./data.remote.js"`
    );
  });

  it("reads the file an import of the app names, and nothing outside the app's sources", () => {
    expect(program.moduleOf(literal(test, "#lib/tp/barrel.js"))?.fileName).toBe(
      path("lib/tp/barrel.ts")
    );
    for (const outside of [
      "zod",
      "$app/server",
      "./Card.svelte",
      "@nocturne/api-client",
      "../../app.js",
      "../../../vite.config.ts",
      "unknown-package.js",
      "$app/navigation",
    ]) {
      expect(program.moduleOf(literal(test, outside)), outside).toBeNull();
    }
    expect(program.checker.getAmbientModules()).toEqual([]);
  });

  it("fails on a specifier of the app that does not resolve, and on one it never read", () => {
    expect(() => program.moduleOf(literal(test, "./nope"))).toThrow(
      `${path("lib/tp/a.test.ts")}:9: "./nope" names a module of the app that does not resolve`
    );
    const bare = typeProgram(FILES);
    expect(() => bare.moduleOf(literal(bare.file(TEST.path), "$app/navigation"))).toThrow(
      `${path("lib/tp/a.test.ts")}:25: "$app/navigation" is no module the program read`
    );
  });

  const initialiser = (name: string) =>
    nodes(test, ts.isVariableDeclaration).find((declaration) => declaration.name.getText() === name)
      ?.initializer as ts.Expression;

  it.each([
    ["dynamic", "lib/tp/barrel.ts"],
    ["parenthesised", "lib/tp/data.remote.ts"],
    ["pending", "lib/tq/more.ts"],
  ])("reads the file the import call %s names, awaited or not", (name, file) => {
    expect(program.dynamicImportOf(initialiser(name))?.fileName).toBe(path(file));
  });

  it.each(["pkg", "called", "computed", "empty", "holder"])(
    "reads %s, which imports no module of the program, as no import call",
    (name) => {
      expect(program.dynamicImportOf(initialiser(name))).toBeNull();
    }
  );

  it("fails on an import call of a module of the app that does not resolve", () => {
    expect(() => program.dynamicImportOf(initialiser("lostDynamic"))).toThrow(
      `${path("lib/tp/a.test.ts")}:34: "./gone-too.js" names a module of the app that does not resolve`
    );
  });

  it("holds a module a reference names, imported or not", () => {
    const named = program.moduleOf(literal(test, "#lib/test-utils/tree-scan.js"));
    expect(named?.fileName).toBe(path(TREE_SCAN));
    expect(program.file(join(SRC, TREE_SCAN))).toBe(named);
    expect(() => typeProgram(FILES).file(join(SRC, TREE_SCAN))).toThrow(
      `The program holds no file at ${join(SRC, TREE_SCAN)}`
    );
  });

  it("reads every export of a module that resolves in the program", () => {
    const exports = program.exportsOf(program.file(BARREL.path));
    expect([...exports.keys()].sort()).toEqual(["loadData", "more"]);
    expect(exports.get("loadData")).toEqual([getData]);
    expect(program.exportsOf(program.file(SCRIPT.path))).toEqual(new Map());
    expect(() => program.exportsOf(program.file(BROKEN.path))).toThrow(
      `${path("lib/tp/broken.ts")}:1: "absent" is not an export of "../tq/more.js"`
    );
  });

  it.each([
    ["a renamed import", REMOTE, "read", { module: "$app/server", name: "query" }],
    ["a re-export", TEST, "fromBarrel", { module: "$app/server", name: "query" }],
    ["a namespace import", TEST, "kit", { module: "$app/server", name: "*" }],
    ["a default import", TEST, "Card", { module: "./Card.svelte", name: "default" }],
    ["a named import", TEST, "z", { module: "zod", name: "z" }],
  ])("reads what %s is imported as outside the program", (_name, file, name, imported) => {
    expect(program.importOf(use(program.file(file.path), name))).toEqual(imported);
  });

  it.each(["load", "nowhere", "fallback", "holder"])(
    "reads %s, which nothing outside the program gives, as no import",
    (name) => {
      expect(program.importOf(use(test, name))).toBeNull();
    }
  );

  it("builds one program for the same files and references, and another for any other", () => {
    expect(
      typeProgram(
        FILES.map((file) => ({ ...file })),
        mocks
      )
    ).toBe(program);
    const changed = typeProgram(
      [{ ...TEST, text: `${TEST.text}\nload;` }, ...FILES.slice(1)],
      mocks
    );
    expect(changed).not.toBe(program);
    expect(changed.file(TEST.path).text).toBe(`${TEST.text}\nload;`);
    expect(typeProgram(FILES, (file) => mocks(file))).not.toBe(program);
  });

  it("reads a given text over the file on disk, and the file on disk once for every program", () => {
    const given = typeProgram([at(TREE_SCAN, "export const given = 1;")]);
    expect(given.file(join(SRC, TREE_SCAN)).text).toBe("export const given = 1;");
    const importing = (text: string) =>
      typeProgram([at("lib/tp/b.test.ts", `import "#lib/test-utils/tree-scan.js";\n${text}`)]);
    const read = importing("1;").file(join(SRC, TREE_SCAN));
    expect(read.text).toBe(readFileSync(join(SRC, TREE_SCAN), "utf8"));
    expect(importing("2;").file(join(SRC, TREE_SCAN))).toBe(read);
  });

  it.each([
    ["a file not on disk", "lib/tp/absent.ts"],
    ["a file outside src", "../vite.config.ts"],
  ])("holds no root that is %s", (_name, name) => {
    expect(() => typeProgram([at(name)])).toThrow(
      `The program holds no file at ${join(SRC, name).replaceAll("\\", "/")}`
    );
  });
});
