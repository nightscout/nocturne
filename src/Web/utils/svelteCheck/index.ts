#!/usr/bin/env node --experimental-strip-types

// Type-checks the Svelte package it is run from.

import { spawnSync } from "node:child_process";
import { createRequire } from "node:module";
import path from "node:path";

const bin = createRequire(path.resolve("package.json")).resolve(
  "svelte-check-native/bin/svelte-check-native.js"
);

const { error, signal, status } = spawnSync(
  process.execPath,
  [
    bin,
    // Without it, props of another workspace package's components are not checked.
    "--external-components",
    "--tsconfig",
    "./tsconfig.json",
    ...process.argv.slice(2),
  ],
  {
    stdio: "inherit",
    env: {
      ...process.env,
      // tsrs, the Rust port of the TypeScript 7 checker, a devDependency of the workspace root. The
      // checker still picks its mode by @typescript/native: from 7.1 it reads Svelte files through a
      // content mapper, where --external-components does not run, so that stays on 7.0.
      SVN_ENGINE: "tsrs",
      // The replay of an unchanged run misses modules added or removed outside the package.
      SVN_DISABLE_REPLAY: "1",
    },
  }
);
if (error) throw error;
if (signal) process.kill(process.pid, signal);
process.exit(status ?? 1);
