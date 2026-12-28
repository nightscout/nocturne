/* eslint-disable security/detect-non-literal-fs-filename -- every path is under a temporary directory */
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { afterEach, describe, expect, it } from "vitest";
import { assertServerImportsResolve, bareSpecifiers } from "../server-imports.js";

const names = (source) => [...bareSpecifiers(source)].sort();

describe("bareSpecifiers", () => {
  it("reads every form of import and require", () => {
    const source = [
      'import a from "pkg-a";',
      "import { b } from 'pkg-b/sub';",
      'import "pkg-c";',
      'export * from "@scope/pkg-d";',
      'const e = await import("pkg-e");',
      'import {\n  f,\n} from "pkg-f";',
      'const g = __require("pkg-g");',
      'const h = require("pkg-h");',
    ].join("\n");

    expect(names(source)).toEqual([
      "@scope/pkg-d",
      "pkg-a",
      "pkg-b/sub",
      "pkg-c",
      "pkg-e",
      "pkg-f",
      "pkg-g",
      "pkg-h",
    ]);
  });

  it("leaves out what Node does not look up in node_modules", () => {
    const source = [
      'import a from "./relative.js";',
      'import b from "../up.js";',
      'import c from "/absolute.js";',
      'import d from "node:fs";',
      'import e from "fs";',
      'import f from "fs/promises";',
      'import g from "#lib/alias";',
      'import h from "file:///x.js";',
      'import i from "data:text/javascript,1";',
    ].join("\n");

    expect(bareSpecifiers(source).size).toBe(0);
  });

  it.each([
    ["a whole-line comment", '// import("x")\nimport("kept");'],
    ["a trailing comment", 'import("kept"); // import("x")'],
    ["a block comment", '/*\n import("x")\n*/\nimport("kept");'],
    ["a one-line block comment", '/** @type {import("x").Y} */ import("kept");'],
    ["a block comment that opens mid-line", 'import("kept"); /* import("x")\n import("y") */'],
    ["a block comment inside a line", 'const a = /** @type {import("x")} */ (import("kept"));'],
  ])("does not read %s", (_, source) => {
    expect(names(source)).toEqual(["kept"]);
  });

  it("keeps a // inside a string", () => {
    expect(names('const url = "http://x.test"; import("kept");')).toEqual(["kept"]);
  });

  it("treats a dynamic import that handles its own rejection as optional", () => {
    expect(names('await import("a").catch(() => null);')).toEqual([]);
    expect(names('await import("b").then((mod) => mod.default).catch(() => null);')).toEqual([]);
  });

  it("does not treat a later unrelated catch as handling the import", () => {
    expect(names('const a = await import("a"); other().catch(() => null);')).toEqual(["a"]);
    expect(names('import("b").then((m) => m.x); other().catch(() => null);')).toEqual(["b"]);
  });

  it("treats a call inside a try block as optional, and a call after it as required", () => {
    const source = [
      "try {",
      '  zlib = __require("optional-a");',
      '  await import("optional-b");',
      "} catch {}",
      'const c = __require("required");',
    ].join("\n");

    expect(names(source)).toEqual(["required"]);
  });

  it("makes nothing optional in a try block it reads as unclosed", () => {
    const source = [
      "try { if (/^{/.test(s)) a = 1; } catch {}",
      'const b = require("required");',
    ].join("\n");

    expect(names(source)).toEqual(["required"]);
  });
});

describe("assertServerImportsResolve", () => {
  const roots = [];

  afterEach(() => {
    for (const root of roots.splice(0)) rmSync(root, { recursive: true });
  });

  function write(root, files) {
    for (const [path, content] of Object.entries(files)) {
      mkdirSync(join(root, path, ".."), { recursive: true });
      writeFileSync(join(root, path), content);
    }
  }

  function installed(name) {
    return {
      [`node_modules/${name}/package.json`]: JSON.stringify({ name, main: "index.js" }),
      [`node_modules/${name}/index.js`]: "",
    };
  }

  function manifest(...dependencies) {
    return JSON.stringify({ dependencies: Object.fromEntries(dependencies.map((d) => [d, "1"])) });
  }

  function workspace(files) {
    const root = mkdtempSync(join(tmpdir(), "server-imports-"));
    roots.push(root);
    write(root, files);
    return join(root, "packages/app");
  }

  const app = (...dependencies) => ({
    "packages/app/package.json": manifest(...dependencies),
    "packages/app/build/handler.js": "",
  });

  it("names the file when no package.json is above it", () => {
    const root = mkdtempSync(join(tmpdir(), "server-imports-"));
    roots.push(root);
    write(root, { "build/server/x.js": 'import dep from "dep";' });

    expect(() => assertServerImportsResolve(root)).toThrow("No package.json above");
  });

  it("accepts a build whose imports are declared and installed", () => {
    const root = workspace({
      ...app("dep"),
      ...Object.fromEntries(
        Object.entries(installed("dep")).map(([path, content]) => [`packages/app/${path}`, content])
      ),
      "packages/app/build/server/chunks/a.js": 'import dep from "dep"; import "node:fs";',
      "packages/app/server.js": 'import "./build/handler.js";',
    });

    expect(() => assertServerImportsResolve(root)).not.toThrow();
  });

  it("names a package that only the workspace root installs and the app does not declare", () => {
    const root = workspace({
      ...app(),
      ...installed("onlyroot"),
      "packages/app/build/server/chunks/a.js": 'import "onlyroot";',
    });

    expect(() => assertServerImportsResolve(root)).toThrow(
      "onlyroot (imported by build/server/chunks/a.js): not declared in package.json"
    );
  });

  it("names a declared package that the install does not hold", () => {
    const root = workspace({
      ...app("missing"),
      "packages/app/build/server/chunks/a.js": 'import "missing";',
    });

    expect(() => assertServerImportsResolve(root)).toThrow(
      "missing (imported by build/server/chunks/a.js): ERR_MODULE_NOT_FOUND"
    );
  });

  it.each([
    ["a server chunk", "build/server/chunks/a.js"],
    ["the handler", "build/handler.js"],
    ["server.js", "server.js"],
    ["a module beside server.js", "server-origin-warning.js"],
    ["the bridge", "../bridge/dist/index.js"],
  ])("names a module %s imports that is not declared", (_, file) => {
    const root = workspace({ ...app(), [`packages/app/${file}`]: 'import "undeclared-xyz";' });
    write(join(root, ".."), { "bridge/package.json": manifest() });

    expect(() => assertServerImportsResolve(root)).toThrow(`undeclared-xyz (imported by ${file})`);
  });

  it("reads the bridge against the bridge's own dependencies", () => {
    const root = workspace({
      ...app(),
      "packages/bridge/package.json": manifest("socket"),
      ...Object.fromEntries(
        Object.entries(installed("socket")).map(([path, content]) => [
          `packages/bridge/${path}`,
          content,
        ])
      ),
      "packages/bridge/dist/index.js": 'import "socket";',
    });

    expect(() => assertServerImportsResolve(root)).not.toThrow();
  });

  it.each(["client", "prerendered"])("does not read build/%s, which the browser loads", (dir) => {
    const root = workspace({
      ...app(),
      [`packages/app/build/${dir}/a.js`]: 'import "undeclared-xyz";',
    });

    expect(() => assertServerImportsResolve(root)).not.toThrow();
  });
});
