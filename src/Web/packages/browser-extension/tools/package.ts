/* eslint-disable security/detect-non-literal-fs-filename -- every path is under this package or the web workspace */
// Writes the store packages for a finished `pnpm run build` into artifacts/: one zip per browser,
// and the source package addons.mozilla.org asks for with the Firefox one.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import {
  ARTIFACTS_DIR,
  PACKAGE_DIR,
  TARGETS,
  extensionZipName,
  filesUnder,
  packageVersion,
  sourceFiles,
  sourceZipName,
  zipFiles,
} from "./archive.ts";

const version = packageVersion();
mkdirSync(ARTIFACTS_DIR, { recursive: true });

for (const target of TARGETS) {
  const dist = join(PACKAGE_DIR, "dist", target);
  const manifestPath = join(dist, "manifest.json");
  if (!existsSync(manifestPath)) {
    throw new Error(`dist/${target} has no build. Run pnpm run build first.`);
  }
  const manifest: { version?: string } = JSON.parse(readFileSync(manifestPath, "utf8"));
  if (manifest.version !== version) {
    throw new Error(
      `dist/${target} is version ${manifest.version}, not ${version}. Run pnpm run build again.`
    );
  }
  const path = join(ARTIFACTS_DIR, extensionZipName(target, version));
  writeFileSync(path, zipFiles(filesUnder(dist)));
  console.log(path);
}

const source = sourceFiles();
const sourcePath = join(ARTIFACTS_DIR, sourceZipName(version));
writeFileSync(sourcePath, zipFiles(source));
console.log(`${sourcePath} (${source.size} files)`);
