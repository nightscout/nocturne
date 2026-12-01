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

const sameMaps = (a, b) =>
  JSON.stringify([a.statementMap, a.fnMap, a.branchMap]) === JSON.stringify([b.statementMap, b.fnMap, b.branchMap]);

// A file's maps come from its source, so every shard that loads it has the same ones, and the hit
// counts add index by index. istanbul's own merge keys entries by location instead, which folds the
// entries that share one (several in compiled Svelte) and so reports fewer branches than one run.
const merged = {};
for (const input of inputs) {
  // eslint-disable-next-line security/detect-non-literal-fs-filename -- paths come from the CI step
  for (const [path, file] of Object.entries(JSON.parse(readFileSync(input, "utf8")))) {
    const into = merged[path];
    if (!into) {
      merged[path] = file;
    } else if (sameMaps(into, file)) {
      for (const k in file.s) into.s[k] += file.s[k];
      for (const k in file.f) into.f[k] += file.f[k];
      for (const k in file.b) file.b[k].forEach((hits, arm) => (into.b[k][arm] += hits));
    } else {
      const fileCoverage = libCoverage.createFileCoverage(into);
      fileCoverage.merge(file);
      merged[path] = fileCoverage.toJSON();
    }
  }
}

const context = libReport.createContext({ dir: outDir, coverageMap: libCoverage.createCoverageMap(merged) });
reports.create("cobertura", { projectRoot: process.cwd(), file: "cobertura-coverage.xml" }).execute(context);
reports.create("text-summary").execute(context);
