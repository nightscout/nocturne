/* eslint-disable security/detect-non-literal-fs-filename -- every path is under this package or the web workspace */
import { spawnSync } from "node:child_process";
import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import { join, relative } from "node:path";
import { fileURLToPath } from "node:url";
import { zipSync, type Zippable } from "fflate";
import type { Target } from "../src/lib/target";

export const TARGETS: readonly Target[] = ["chrome", "firefox"];

/** This package's directory. */
export const PACKAGE_DIR = fileURLToPath(new URL("..", import.meta.url));

/** `src/Web`, the pnpm workspace this package belongs to. */
export const WORKSPACE_DIR = join(PACKAGE_DIR, "../..");

export const ARTIFACTS_DIR = join(PACKAGE_DIR, "artifacts");

export function packageVersion(): string {
  const pkg: unknown = JSON.parse(readFileSync(join(PACKAGE_DIR, "package.json"), "utf8"));
  if (typeof pkg === "object" && pkg && "version" in pkg && typeof pkg.version === "string")
    return pkg.version;
  throw new Error("package.json has no version");
}

export const extensionZipName = (target: Target, version: string) =>
  `nocturne-${target}-${version}.zip`;
export const sourceZipName = (version: string) => `nocturne-source-${version}.zip`;

/** Every file under a directory, by its path relative to that directory with forward slashes. */
export function filesUnder(dir: string): Map<string, Uint8Array> {
  const files = new Map<string, Uint8Array>();
  const walk = (path: string) => {
    for (const entry of readdirSync(path, { withFileTypes: true })) {
      const full = join(path, entry.name);
      if (entry.isDirectory()) walk(full);
      else if (entry.isFile())
        files.set(relative(dir, full).replaceAll("\\", "/"), readFileSync(full));
    }
  };
  walk(dir);
  return files;
}

/**
 * A zip of the files in name order, every entry dated 1980-01-01, so the same files always give the
 * same bytes.
 */
export function zipFiles(files: Map<string, Uint8Array>): Uint8Array {
  const tree: Zippable = {};
  for (const [name, data] of [...files].sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))) {
    tree[name] = [data, { mtime: new Date(1980, 0, 1), level: 9 }];
  }
  return zipSync(tree);
}

/** The workspace packages this package depends on, directly or through another, by directory. */
function workspaceClosure(): string[] {
  const manifest = readFileSync(join(WORKSPACE_DIR, "pnpm-workspace.yaml"), "utf8");
  const patterns = [...manifest.matchAll(/^\s+- "([^"]+)"$/gm)].map((match) => match[1] ?? "");
  const dirs = patterns.flatMap((pattern) =>
    pattern.endsWith("/*")
      ? readdirSync(join(WORKSPACE_DIR, pattern.slice(0, -2)), { withFileTypes: true })
          .filter((entry) => entry.isDirectory())
          .map((entry) => `${pattern.slice(0, -2)}/${entry.name}`)
      : [pattern]
  );

  const byName = new Map<string, { dir: string; dependencies: string[] }>();
  for (const dir of dirs) {
    const path = join(WORKSPACE_DIR, dir, "package.json");
    if (!existsSync(path)) continue;
    const pkg: { name?: string } & Record<string, unknown> = JSON.parse(readFileSync(path, "utf8"));
    const dependencies = [
      "dependencies",
      "devDependencies",
      "peerDependencies",
      "optionalDependencies",
    ].flatMap((field) => {
      const value = pkg[field];
      if (typeof value !== "object" || !value) return [];
      return Object.entries(value)
        .filter(([, range]) => typeof range === "string" && range.startsWith("workspace:"))
        .map(([name]) => name);
    });
    if (pkg.name) byName.set(pkg.name, { dir, dependencies });
  }

  const seen = new Set<string>();
  const visit = (name: string) => {
    const pkg = byName.get(name);
    if (!pkg || seen.has(pkg.dir)) return;
    seen.add(pkg.dir);
    pkg.dependencies.forEach(visit);
  };
  visit("@nocturne/browser-extension");
  return [...seen].sort();
}

/**
 * The files a reviewer needs to build the extension from source: the workspace's root files and
 * patches, every workspace package the extension depends on (with the vendored water-ui whole), and
 * the generated API client, which the API's .NET build writes and git ignores. The files come from
 * the working tree, so the package matches the build next to it.
 */
export function sourceFiles(): Map<string, Uint8Array> {
  const pathspecs = [":(glob)*", "patches", ...workspaceClosure()].map((path) =>
    path.startsWith("vendor/water-ui/") ? "vendor/water-ui" : path
  );
  const listed = spawnSync(
    "git",
    ["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", ...pathspecs],
    {
      cwd: WORKSPACE_DIR,
      encoding: "utf8",
      maxBuffer: 64 * 1024 * 1024,
    }
  );
  if (listed.status !== 0) throw new Error(`git ls-files failed: ${listed.stderr}`);

  const files = new Map<string, Uint8Array>();
  for (const name of listed.stdout.split("\0")) {
    const path = join(WORKSPACE_DIR, name);
    if (name && existsSync(path) && statSync(path).isFile()) files.set(name, readFileSync(path));
  }
  for (const [name, data] of filesUnder(join(WORKSPACE_DIR, "packages/api-client/src"))) {
    files.set(`packages/api-client/src/${name}`, data);
  }
  if (!files.has("packages/api-client/src/nocturne-api-client.ts")) {
    throw new Error(
      "The generated API client is missing. Build the API once: dotnet build src/API/Nocturne.API"
    );
  }
  files.set("README.md", readFileSync(join(PACKAGE_DIR, "store/SOURCE-README.md")));
  return files;
}
