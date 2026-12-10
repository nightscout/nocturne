// svelte-check holds the whole app in one TypeScript program, which passes Node's default heap.
// The flag goes on the node command line because an inline NODE_OPTIONS prefix fails under pnpm on Windows.
import { spawnSync } from "node:child_process";
import { createRequire } from "node:module";

const HEAP_MB = 8192;

const bin = createRequire(import.meta.url).resolve(
  "svelte-check/bin/svelte-check"
);

const { error, signal, status } = spawnSync(
  process.execPath,
  [`--max-old-space-size=${HEAP_MB}`, bin, ...process.argv.slice(2)],
  { stdio: "inherit" }
);
if (error) throw error;
if (signal) process.kill(process.pid, signal);
process.exit(status ?? 1);
