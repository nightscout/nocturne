import { fileURLToPath } from "node:url";
import { join, relative } from "node:path";
import { describe, expect, it } from "vitest";
import { sourceFiles } from "../test-utils/source-files";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";
import { typeProgram, type ProgramFile } from "../test-utils/type-program";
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

/** The modules of `files` that export `name`, by a declaration, a list or a re-export. */
function modulesExporting(name: string, files: ProgramFile[]): string[] {
  const program = typeProgram(files);
  return files
    .filter(({ path }) => program.exportsOf(program.file(path)).has(name))
    .map(({ path }) => relative(SRC, path));
}

describe("a command listed as changing nothing", () => {
  const modules = sourceFiles(SRC, { extensions: [".remote.ts"] }).map((path) => ({ path }));

  it("is looked for in the written and the generated modules", () => {
    const generated = modules.filter(({ path }) => path.endsWith(".generated.remote.ts"));

    expect(generated.length).toBeGreaterThan(0);
    expect(modules.length).toBeGreaterThan(generated.length);
  });

  it.each([...READ_ONLY_COMMANDS])(
    "has the name %s to itself",
    (name) => {
      expect(modulesExporting(name, modules)).toHaveLength(1);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("is found however a module exports it", () => {
    const at = (file: string, text: string) => ({ path: join(SRC, "lib/api", file), text });
    const files = [
      at("a.remote.ts", "export const read = () => 1;"),
      at("b.remote.ts", "const read = () => 1; export { read };"),
      at("c.remote.ts", "const write = () => 1; export { write as read };"),
      at("d.remote.ts", 'export { read } from "./a.remote";'),
      at("e.remote.ts", "const read = () => 1; export const other = read;"),
    ];

    expect(modulesExporting("read", files)).toHaveLength(4);
  });
});
