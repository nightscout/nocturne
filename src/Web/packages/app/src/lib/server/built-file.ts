import { existsSync } from "node:fs";
import { resolve } from "node:path";

/**
 * A file of the production build by its path under `build`, or null when there is none. The build
 * is under the app: the working directory, or `packages/app` below it in the image.
 */
export function builtFile(path: string): string | null {
  const candidates = [
    resolve(process.cwd(), "build", path),
    resolve(process.cwd(), "packages/app/build", path),
  ];
  // eslint-disable-next-line security/detect-non-literal-fs-filename -- fixed paths under the working directory
  return candidates.find((candidate) => existsSync(candidate)) ?? null;
}
