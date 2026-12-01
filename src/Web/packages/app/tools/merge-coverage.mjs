// Merges the istanbul coverage (coverage-final.json) of the browser suite's CI shards into one
// Cobertura report, as one unsharded run would write it. A file loads in several shards, and
// Cobertura's condition-coverage counts a line's branch arms without saying which, so only the raw
// maps add up the arms that different shards hit.
//
//   node tools/merge-coverage.mjs <out-dir> <coverage-final.json>...
//
// Run from this package: Cobertura paths are relative to it, like vitest's own report. The istanbul
// libraries are the ones @vitest/coverage-v8 writes its reports with.
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";

const [outDir, ...inputs] = process.argv.slice(2);
if (!outDir || inputs.length === 0) {
  console.error("usage: node tools/merge-coverage.mjs <out-dir> <coverage-final.json>...");
  process.exit(2);
}

const require = createRequire(import.meta.resolve("@vitest/coverage-v8"));
const libCoverage = require("istanbul-lib-coverage");
const libReport = require("istanbul-lib-report");
const reports = require("istanbul-reports");

const coverageMap = libCoverage.createCoverageMap({});
// eslint-disable-next-line security/detect-non-literal-fs-filename -- paths come from the CI step
for (const input of inputs) coverageMap.merge(JSON.parse(readFileSync(input, "utf8")));

const context = libReport.createContext({ dir: outDir, coverageMap });
reports.create("cobertura", { projectRoot: process.cwd(), file: "cobertura-coverage.xml" }).execute(context);
reports.create("text-summary").execute(context);
