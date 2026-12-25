import { fileURLToPath } from "node:url";
import { defineConfig } from "vitest/config";
import { hungRun } from "../../hung-run.js";

export default defineConfig({
  root: fileURLToPath(new URL(".", import.meta.url)),
  plugins: [hungRun({ limit: 1_000 })],
  test: { include: ["never-loads.fixture.js"] },
});
