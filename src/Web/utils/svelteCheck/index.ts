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
    // The replay of an unchanged run misses modules added or removed outside the package.
    env: { ...process.env, SVN_DISABLE_REPLAY: "1" },
  }
);
if (error) throw error;
if (signal) process.kill(process.pid, signal);
process.exit(status ?? 1);
