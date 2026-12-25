/* eslint-disable security/detect-non-literal-fs-filename -- every path is under this package, its artifacts or a temporary directory */
// Does what an addons.mozilla.org reviewer does with the source package: unpacks it into an empty
// directory, installs from the lockfile, builds, and compares the build with the store zips.
// Exits non-zero on the first difference.
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { unzipSync } from "fflate";
import {
  ARTIFACTS_DIR,
  TARGETS,
  extensionZipName,
  filesUnder,
  packageVersion,
  sourceZipName,
} from "./archive.ts";

const version = packageVersion();
const root = mkdtempSync(join(tmpdir(), "nocturne-source-"));
const keep = process.argv.includes("--keep");

/** The pnpm running this script, so the check installs with the same major version. */
function pnpm(args: string[], cwd: string) {
  const execPath = process.env["npm_execpath"];
  const result =
    execPath && /\.[cm]?js$/.test(execPath)
      ? spawnSync(process.execPath, [execPath, ...args], { cwd, stdio: "inherit" })
      : spawnSync(`pnpm ${args.join(" ")}`, { cwd, stdio: "inherit", shell: true });
  if (result.status !== 0) throw new Error(`pnpm ${args.join(" ")} exited with ${result.status}`);
}

try {
  for (const [name, data] of Object.entries(
    unzipSync(readFileSync(join(ARTIFACTS_DIR, sourceZipName(version))))
  )) {
    if (name.endsWith("/")) continue;
    mkdirSync(dirname(join(root, name)), { recursive: true });
    writeFileSync(join(root, name), data);
  }
  console.log(`Unpacked the source package into ${root}`);

  pnpm(["install", "--frozen-lockfile", "--filter", "@nocturne/browser-extension..."], root);
  pnpm(["--filter", "@nocturne/browser-extension", "run", "build"], root);

  let differences = 0;
  for (const target of TARGETS) {
    const built = filesUnder(join(root, "packages/browser-extension/dist", target));
    const packaged = new Map(
      Object.entries(
        unzipSync(readFileSync(join(ARTIFACTS_DIR, extensionZipName(target, version))))
      )
    );
    for (const name of new Set([...built.keys(), ...packaged.keys()])) {
      const a = built.get(name);
      const b = packaged.get(name);
      if (!a || !b || Buffer.compare(a, b) !== 0) {
        differences++;
        console.error(
          `${target}: ${name} ${!a ? "is only in the store zip" : !b ? "is only in the rebuild" : "differs"}`
        );
      }
    }
    console.log(`${target}: compared ${built.size} files`);
  }
  if (differences > 0)
    throw new Error(`The rebuild differs from the store zips in ${differences} files`);
  console.log("The source package rebuilds the store zips exactly.");
} finally {
  if (keep) console.log(`Kept ${root}`);
  else rmSync(root, { recursive: true, force: true });
}
