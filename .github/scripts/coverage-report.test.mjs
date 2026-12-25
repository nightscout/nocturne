// node --test .github/scripts/coverage-report.test.mjs
import assert from "node:assert/strict";
import { test } from "node:test";
import { COVERED_SOURCES, renderMarkdown, summarise, unmeasuredLines } from "./coverage-report.mjs";

const app = "src/Web/packages/app/";

test("the app's sources are the files its vitest coverage includes (coverage-sources.js)", () => {
  for (const path of ["src/lib/a.ts", "src/lib/a.svelte.ts", "src/routes/+page.svelte", "src/hooks.server.js"]) {
    assert.equal(COVERED_SOURCES.app(app + path), true, path);
  }
  for (const path of [
    "vitest.config.ts",
    "vitest.browser.config.ts",
    "tools/merge-coverage.mjs",
    "tools/ensure-check-deps.mjs",
    "src/app.css",
    "src/lib/a.test.ts",
    "src/lib/A.svelte.test.ts",
    "src/lib/A.test.svelte",
    "src/lib/test-stubs/app-paths.ts",
    "src/lib/api/generated/glucose.generated.remote.ts",
    "src/lib/api/api-client.generated.ts",
    "src/app.d.ts",
  ]) {
    assert.equal(COVERED_SOURCES.app(app + path), false, path);
  }
  assert.equal(COVERED_SOURCES.app("src/Web/packages/portal/src/lib/a.ts"), false);
});

test("only changed app sources that no report covers count as not measured", () => {
  const files = new Map([[app + "src/lib/measured.ts", new Map()]]);
  const added = new Map([
    [app + "src/lib/a.svelte", new Set([1, 2, 3])],
    [app + "src/lib/measured.ts", new Set([1])],
    [app + "src/lib/a.svelte.test.ts", new Set([1])],
    [app + "vitest.config.ts", new Set([1])],
    ["src/API/Program.cs", new Set([1])],
  ]);
  assert.deepEqual(unmeasuredLines(files, added, ["app"]), { lines: 3, files: 1, areas: ["app"] });
});

test("an incomplete area is left out and said to be, not reported low", () => {
  const areas = { ...summarise(new Map([["src/Web/packages/bot/src/a.ts", new Map([[1, { hits: 1, covered: 0, total: 0 }]])]])), app: null };
  const markdown = renderMarkdown({ areas, baseline: { areas: { app: { lines: 10, coveredLines: 9, branches: 0, coveredBranches: 0 } } }, incomplete: ["app"], threshold: 60 });
  assert.doesNotMatch(markdown, /\| app \|/);
  assert.match(markdown, /\| bot \| 100\.0%/);
  assert.match(markdown, /\*\*Incomplete:\*\* the app coverage is left out/);
});

test("a baseline older than the pull request's base says how far back it is", () => {
  const areas = { API: { lines: 10, coveredLines: 5, branches: 0, coveredBranches: 0 } };
  const baseline = { commit: "0123456789abcdef", areas };
  const at = (baselineBehind) => renderMarkdown({ areas, baseline, baselineBehind, threshold: 60 });

  assert.match(at(0), /against main at `0123456`\./);
  assert.match(at(1), /against main at `0123456`, 1 commit before this pull request's base: the nearest earlier commit with a coverage report\./);
  assert.match(at(3), /`0123456`, 3 commits before/);
});
