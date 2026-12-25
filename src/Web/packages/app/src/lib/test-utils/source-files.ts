import { existsSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

/** The sources of `@nocturne/ui`, whose texts wuchale extracts into the app's catalogue. */
export const UI_SRC = fileURLToPath(
  new URL("../../../node_modules/@nocturne/ui/src", import.meta.url)
);

export interface SourceFileOptions {
  /** File name endings to return, such as `.svelte` or `.svelte.ts`. */
  extensions: readonly string[];
  /** Directory names to skip, wherever they sit, in addition to `node_modules` and `.svelte-kit`. */
  skip?: readonly string[];
}

const DEFAULT_SKIPPED = ["node_modules", ".svelte-kit"] as const;

export function sourceFiles(dir: string, { extensions, skip = [] }: SourceFileOptions): string[] {
  const skipped = new Set<string>([...DEFAULT_SKIPPED, ...skip]);
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) {
      return skipped.has(entry.name) ? [] : sourceFiles(path, { extensions, skip });
    }
    return extensions.some((extension) => entry.name.endsWith(extension)) ? [path] : [];
  });
}

/** The `src` directory of every package under `packagesDir`. */
export function packageSourceRoots(packagesDir: string): string[] {
  return readdirSync(packagesDir, { withFileTypes: true })
    .filter((entry) => entry.isDirectory() && existsSync(join(packagesDir, entry.name, "src")))
    .map((entry) => join(packagesDir, entry.name, "src"));
}

export function packageSourceFiles(packagesDir: string, options: SourceFileOptions): string[] {
  return packageSourceRoots(packagesDir).flatMap((root) => sourceFiles(root, options));
}
