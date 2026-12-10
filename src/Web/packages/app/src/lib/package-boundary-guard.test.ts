import { readdirSync, readFileSync } from "node:fs";
import { dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { TREE_SCAN_TIMEOUT_MS } from "./test-utils/tree-scan";

/**
 * StrykerJS copies only this package into its sandbox, so a file that reaches
 * above it by a relative path is missing there and the dry run fails. Files
 * outside the package come in through a workspace package the app depends on,
 * which `node_modules` links inside the package.
 *
 * It reads the specifier of an import, an export from, a dynamic import, a
 * `vi.mock` and a `new URL(..., import.meta.url)`, and resolves it against the
 * file's directory without following links. A path built from a variable is
 * judged by the literal text before its first `${`.
 *
 * It does not read `import.meta.glob("../..")`, a root-absolute specifier
 * (`"/x"`) or a path joined by concatenation, so a path built those ways is not
 * checked.
 */
const APP_ROOT = fileURLToPath(new URL("../..", import.meta.url));

const SCANS_EVERY_PACKAGE =
  "it scans the sources of every package in the monorepo, which is its purpose";
const ALLOWED = new Map([
  ["src/lib/context-keys.test.ts", SCANS_EVERY_PACKAGE],
  ["src/lib/utils/key-literal-guard.test.ts", SCANS_EVERY_PACKAGE],
]);

const SPECIFIER = String.raw`(\.{1,2}(?:/[^"'\`\s]*)?)`;
const QUOTE = String.raw`["'\`]`;
const REFERENCES = [
  new RegExp(
    String.raw`\b(?:import|export)\b[^;"'\`]*?\bfrom\s*${QUOTE}${SPECIFIER}`,
    "g"
  ),
  new RegExp(String.raw`\bimport\s*${QUOTE}${SPECIFIER}`, "g"),
  new RegExp(
    String.raw`\b(?:import|vi\.(?:mock|doMock|importActual|importMock))\s*\(\s*${QUOTE}${SPECIFIER}`,
    "g"
  ),
  new RegExp(String.raw`new URL\(\s*${QUOTE}${SPECIFIER}`, "g"),
];

interface Escape {
  line: number;
  specifier: string;
}

/**
 * The references in `text`, a file at `file`, that resolve to a path outside
 * `root`.
 */
function escapesOf(file: string, text: string, root: string): Escape[] {
  const found = new Map<number, Escape>();
  for (const pattern of REFERENCES) {
    for (const match of text.matchAll(pattern)) {
      const specifier = match[1].split("${")[0];
      const reaches = relative(root, resolve(dirname(file), specifier));
      if (reaches === ".." || reaches.startsWith(`..${sep}`)) {
        const at = match.index + match[0].lastIndexOf(match[1]);
        found.set(at, {
          line: text.slice(0, at).split("\n").length,
          specifier,
        });
      }
    }
  }
  return [...found.values()].sort((a, b) => a.line - b.line);
}

function sourceFiles(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const path = join(dir, entry.name);
    if (entry.isDirectory())
      return entry.name === "node_modules" || entry.name === ".svelte-kit"
        ? []
        : sourceFiles(path);
    return /\.(?:ts|js|mjs|svelte)$/.test(entry.name) ? [path] : [];
  });
}

describe("the package boundary", () => {
  const root = "/app";
  const file = "/app/src/lib/a/b.ts";
  const up = (levels: number, rest = "") => "../".repeat(levels) + rest;

  const forms: [string, (specifier: string) => string][] = [
    ["an import", (s) => `import { x } from "${s}";`],
    ["an export from", (s) => `export * from "${s}";`],
    ["a side-effect import", (s) => `import "${s}";`],
    ["a dynamic import", (s) => `await import("${s}");`],
    ["a mock", (s) => `vi.mock("${s}", () => ({}));`],
    ["a URL", (s) => `new URL("${s}", import.meta.url);`],
  ];

  it.each(forms)(
    "flags %s that resolves above the package, and the line it is on",
    (_name, form) => {
      const specifier = up(4, "outside/x.js");

      expect(
        escapesOf(
          file,
          `const a = 1;
${form(specifier)}
`,
          root
        )
      ).toEqual([{ line: 2, specifier }]);
    }
  );

  it("judges a path built from a variable by the text before it", () => {
    const text = "new URL(`" + up(4) + "${name}`, import.meta.url);";

    expect(escapesOf(file, text, root)).toEqual([
      { line: 1, specifier: up(4) },
    ]);
  });

  it.each(forms)("leaves %s that stays inside the package", (_name, form) => {
    expect(escapesOf(file, form(up(3, "static/a.js")), root)).toEqual([]);
    expect(escapesOf(file, form("./sibling"), root)).toEqual([]);
    expect(
      escapesOf(file, form(up(3, "node_modules/@nocturne/ui/src/a.css")), root)
    ).toEqual([]);
  });

  it("leaves a package specifier alone", () => {
    expect(
      escapesOf(file, `import z from "@nocturne/translations/data.js";`, root)
    ).toEqual([]);
  });

  it("judges where a path ends, not how many levels it climbs", () => {
    expect(escapesOf(file, `import x from "${up(4, "app/x")}";`, root)).toEqual(
      []
    );
    expect(
      escapesOf(file, `import x from "${up(4, "apple/x")}";`, root)
    ).toHaveLength(1);
  });

  it("walks every kind of source file of the app", () => {
    const kinds = new Set(
      sourceFiles(join(APP_ROOT, "src")).map((path) => path.split(".").pop())
    );

    expect([...kinds]).toEqual(expect.arrayContaining(["svelte", "js", "ts"]));
  });

  const escapesByFile = () =>
    new Map(
      sourceFiles(join(APP_ROOT, "src")).flatMap((path) => {
        const found = escapesOf(path, readFileSync(path, "utf8"), APP_ROOT);
        return found.length
          ? [[relative(APP_ROOT, path).replaceAll(sep, "/"), found] as const]
          : [];
      })
    );

  it(
    "holds for every file of the app but the ones allowed above",
    () => {
      const offenders = [...escapesByFile()]
        .filter(([file]) => !ALLOWED.has(file))
        .flatMap(([file, found]) =>
          found.map(({ line, specifier }) => `${file}:${line} ${specifier}`)
        );

      expect(offenders).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it(
    "allows only a file that still climbs",
    () => {
      const climbing = escapesByFile();

      expect([...ALLOWED.keys()].filter((file) => !climbing.has(file))).toEqual(
        []
      );
    },
    TREE_SCAN_TIMEOUT_MS
  );
});
