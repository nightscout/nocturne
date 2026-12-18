// Merges the istanbul coverage (coverage-final.json) of the browser suite's CI shards into one
// Cobertura report, as one unsharded run would write it. A file loads in several shards, and
// Cobertura's condition-coverage counts a line's branch arms without saying which, so only the raw
// maps add up the arms that different shards hit.
//
//   node tools/merge-coverage.mjs <out-dir> <shard-count> [<coverage-final.json>...]
//
// It writes the report only when it read all <shard-count> of them: a partial merge would read as a
// lower figure, so the coverage job marks the app incomplete instead.
//
// Run from this package: Cobertura paths are relative to it, like vitest's own report. The istanbul
// libraries are the ones @vitest/coverage-v8 writes its reports with.
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";

const [outDir, shardCount, ...inputs] = process.argv.slice(2);
const expected = Number(shardCount);
if (!outDir || !Number.isInteger(expected) || expected < 1) {
  console.error(
    "usage: node tools/merge-coverage.mjs <out-dir> <shard-count> [<coverage-final.json>...]"
  );
  process.exit(2);
}

const require = createRequire(import.meta.resolve("@vitest/coverage-v8"));
const libCoverage = require("istanbul-lib-coverage");
const libReport = require("istanbul-lib-report");
const reports = require("istanbul-reports");

const sameMaps = (a, b) =>
  JSON.stringify([a.statementMap, a.fnMap, a.branchMap]) ===
  JSON.stringify([b.statementMap, b.fnMap, b.branchMap]);

// A shard whose report does not parse (cut short, say) counts as missing.
function readShard(input) {
  let data;
  try {
    // eslint-disable-next-line security/detect-non-literal-fs-filename -- paths come from the CI step
    data = JSON.parse(readFileSync(input, "utf8"));
  } catch (error) {
    if (!(error instanceof SyntaxError)) throw error;
    console.log(
      `::warning::merge-coverage: ${input} is not valid JSON and is left out (${error.message})`
    );
    return null;
  }
  if (typeof data !== "object" || data === null || Array.isArray(data)) {
    console.log(`::warning::merge-coverage: ${input} is not a coverage map and is left out`);
    return null;
  }
  return data;
}

// A file's maps come from its source, so every shard that loads it has the same ones, and the hit
// counts add index by index. istanbul's own merge keys entries by location instead, which folds the
// entries that share one (several in compiled Svelte) and so reports fewer branches than one run.
const merged = {};
let read = 0;
for (const input of inputs) {
  const shard = readShard(input);
  if (!shard) continue;
  read++;
  for (const [path, file] of Object.entries(shard)) {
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

console.log(`merge-coverage: read ${read} of ${expected} shard reports`);
if (read < expected) {
  console.log(
    `::warning::merge-coverage: read ${read} of ${expected} shard reports, so the app's coverage is incomplete and no browser report is written`
  );
  process.exit(0);
}

const context = libReport.createContext({
  dir: outDir,
  coverageMap: libCoverage.createCoverageMap(merged),
});
reports
  .create("cobertura", { projectRoot: process.cwd(), file: "cobertura-coverage.xml" })
  .execute(context);
reports.create("text-summary").execute(context);
