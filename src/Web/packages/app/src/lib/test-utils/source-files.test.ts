import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, relative } from "node:path";
import {
  packageSourceFiles,
  packageSourceRoots,
  sourceFiles,
} from "./source-files";

let root: string;

function touch(...parts: string[]) {
  const path = join(root, ...parts);
  mkdirSync(join(path, ".."), { recursive: true });
  writeFileSync(path, "");
}

const rel = (files: string[]) =>
  files.map((f) => relative(root, f).replaceAll("\\", "/")).sort();

beforeAll(() => {
  root = mkdtempSync(join(tmpdir(), "source-files-"));
  for (const file of [
    "a/one.ts",
    "a/two.svelte",
    "a/three.svelte.ts",
    "a/four.js",
    "a/five.md",
    "a/deep/six.ts",
    "a/deep/generated/hidden.ts",
    "a/node_modules/skipped.ts",
    "a/.svelte-kit/skipped.ts",
    "a/generated/kept.ts",
    "a/dist/extra.ts",
    "packages/app/src/in.ts",
    "packages/app/src/node_modules/out.ts",
    "packages/docs/readme.ts",
    "packages/charts/src/chart.svelte",
  ]) {
    touch(...file.split("/"));
  }
});

afterAll(() => rmSync(root, { recursive: true, force: true }));

describe("sourceFiles", () => {
  it("returns only the named file types, at any depth", () => {
    expect(
      rel(sourceFiles(join(root, "a"), { extensions: [".svelte"] }))
    ).toEqual(["a/two.svelte"]);
    expect(rel(sourceFiles(join(root, "a"), { extensions: [".ts"] }))).toEqual([
      "a/deep/generated/hidden.ts",
      "a/deep/six.ts",
      "a/dist/extra.ts",
      "a/generated/kept.ts",
      "a/one.ts",
      "a/three.svelte.ts",
    ]);
    expect(
      rel(sourceFiles(join(root, "a"), { extensions: [".svelte.ts", ".js"] }))
    ).toEqual(["a/four.js", "a/three.svelte.ts"]);
  });

  it("skips node_modules and .svelte-kit, and any directory it is told to", () => {
    const files = rel(
      sourceFiles(join(root, "a"), {
        extensions: [".ts"],
        skip: ["generated", "dist"],
      })
    );
    expect(files).toEqual(["a/deep/six.ts", "a/one.ts", "a/three.svelte.ts"]);
  });
});

describe("package sources", () => {
  it("names the src directory of each package that has one", () => {
    expect(rel(packageSourceRoots(join(root, "packages")))).toEqual([
      "packages/app/src",
      "packages/charts/src",
    ]);
  });

  it("walks only those directories", () => {
    expect(
      rel(
        packageSourceFiles(join(root, "packages"), {
          extensions: [".ts", ".svelte"],
        })
      )
    ).toEqual(["packages/app/src/in.ts", "packages/charts/src/chart.svelte"]);
  });
});
