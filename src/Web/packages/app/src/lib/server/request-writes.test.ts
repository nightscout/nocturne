import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { relative } from "node:path";
import { describe, expect, it } from "vitest";
import { sourceFiles } from "../test-utils/source-files";
import { mayWrite, READ_ONLY_COMMANDS } from "./request-writes";

const SRC = fileURLToPath(new URL("../..", import.meta.url));

const writes = (method: string, path: string, isRemoteRequest = true) =>
  mayWrite({ request: new Request(`https://a.test${path}`, { method }), isRemoteRequest });

describe("mayWrite", () => {
  it.each(["GET", "HEAD"])("takes a %s for a read", (method) => {
    expect(writes(method, "/_app/remote/abc/updateRole")).toBe(false);
    expect(writes(method, "/reports", false)).toBe(false);
  });

  it("takes a command that changes nothing for a read", () => {
    expect(writes("POST", "/_app/remote/abc/readSummary")).toBe(false);
  });

  it.each([
    ["any other command", "/_app/remote/abc/updateRole", true],
    ["a form keyed with the name", "/_app/remote/abc/updateRole/readSummary", true],
    ["a command of the name with more behind it", "/_app/remote/abc/readSummary/x", true],
    ["a path that only starts like it", "/_app/remote/abc/readSummaryAndClear", true],
    ["the name with no module", "/_app/remote/readSummary", true],
    ["a page that is no remote call", "/_app/remote/abc/readSummary", false],
    ["a form action", "/reports?/remote=abc/readSummary", false],
  ])("takes %s for a write", (_what, path, isRemoteRequest) => {
    expect(writes("POST", path, isRemoteRequest)).toBe(true);
  });
});

describe("a command listed as changing nothing", () => {
  const modules = sourceFiles(SRC, { extensions: [".remote.ts"] });

  it("is looked for in the written and the generated modules", () => {
    expect(modules.some((file) => file.endsWith(".generated.remote.ts"))).toBe(true);
    expect(modules.some((file) => !file.endsWith(".generated.remote.ts"))).toBe(true);
  });

  it.each([...READ_ONLY_COMMANDS])("has the name %s to itself", (name) => {
    const exported = new RegExp(
      `\\bexport (const|let|function|async function) ${name}\\b|\\bas ${name}\\b`
    );
    const named = modules.filter((file) => exported.test(readFileSync(file, "utf8")));

    expect(named.map((file) => relative(SRC, file))).toHaveLength(1);
  });
});
