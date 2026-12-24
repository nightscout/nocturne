import { relative } from "node:path";

/**
 * Vitest ends a test that runs too long, but nothing ends a browser test file that stops outside a
 * test, or whose page is frozen, so no timer of it runs. Each test ends within its timeout, so a
 * run that reports nothing for this long is stuck. The longest silence of a sound run is its cold
 * start.
 */
export const QUIET_LIMIT_MS = 120_000;

/** How long a page gets to answer before it counts as frozen. */
const ANSWER_MS = 5_000;

const NO_ANSWER = Symbol("no answer");

async function answerOf(promise) {
  let timer;
  const late = new Promise((resolve) => (timer = setTimeout(resolve, ANSWER_MS, NO_ANSWER)));
  try {
    return await Promise.race([promise, late]);
  } finally {
    clearTimeout(timer);
  }
}

async function describePage(page, requests) {
  const waiting = [...requests].map((request) => `      ${request.method()} ${request.url()}`);
  const open = waiting.length > 0 ? `\n    requests without an answer:\n${waiting.join("\n")}` : "";
  const alive = await answerOf(page.evaluate(() => true).catch((error) => `${error}`));
  if (alive === true) return `the page answers, so its test file waits for something${open}`;
  if (alive !== NO_ANSWER) return `the page cannot be asked: ${alive}${open}`;
  return `the page is frozen: its script runs without a pause${open}`;
}

/**
 * Ends a browser run that is stuck, and names each file that did not finish, the last test it
 * reported (a frozen page cannot send the start of the one it is in) and what its page was doing. A
 * plugin rather than a reporter in the config, which `--reporter` replaces.
 *
 * @returns {import("vitest/config").Plugin}
 */
export function hungRun({
  limit = QUIET_LIMIT_MS,
  exit = (code) => process.exit(code),
  log = (text) => console.error(text),
} = {}) {
  let vitest;
  let timer;
  const files = new Map();
  const pages = new Map();

  function watchPages() {
    for (const project of vitest.projects) {
      for (const page of project.browser?.provider?.pages?.values() ?? []) {
        if (pages.has(page)) continue;
        const requests = new Set();
        pages.set(page, requests);
        page.on("request", (request) => requests.add(request));
        page.on("requestfinished", (request) => requests.delete(request));
        page.on("requestfailed", (request) => requests.delete(request));
        page.on("close", () => pages.delete(page));
      }
    }
  }

  function heard() {
    watchPages();
    clearTimeout(timer);
    timer = setTimeout(fail, limit);
  }

  async function fail() {
    watchPages();
    const named = (states) => [...files].filter(([, state]) => states(state));
    const started = named((state) => state !== undefined);
    const lines = (started.length > 0 ? started : named(() => true)).map(
      ([file, state]) => `  ${relative(vitest.config.root, file)}: ${state ?? "did not start"}`
    );
    const waiting = started.length > 0 ? files.size - started.length : 0;
    if (waiting > 0) lines.push(`  and ${waiting} more that did not start`);
    const seen = await Promise.all([...pages].map((entry) => describePage(...entry)));
    const title = `The browser tests reported nothing for ${limit / 1000} s. Not finished:`;
    log([title, ...lines, ...seen.map((page) => `  a page: ${page}`)].join("\n"));
    if (process.env.GITHUB_ACTIONS === "true") log(`::error::${[title, ...lines].join("%0A")}`);
    exit(1);
  }

  const reporter = {
    onTestRunStart(specifications) {
      files.clear();
      for (const { moduleId } of specifications) files.set(moduleId, undefined);
      heard();
    },
    onTestModuleQueued({ moduleId }) {
      files.set(moduleId, "loading the file");
      heard();
    },
    onTestModuleCollected({ moduleId }) {
      files.set(moduleId, "no test reported yet");
      heard();
    },
    onTestCaseReady({ module, fullName }) {
      files.set(module.moduleId, `last reported in "${fullName}"`);
      heard();
    },
    onTestCaseResult({ module, fullName }) {
      files.set(module.moduleId, `last reported after "${fullName}"`);
      heard();
    },
    onTestModuleEnd({ moduleId }) {
      files.delete(moduleId);
      heard();
    },
    onTestRunEnd() {
      clearTimeout(timer);
    },
  };

  return {
    name: "nocturne:hung-run",
    configureVitest(context) {
      vitest = context.vitest;
      // Someone who watches may hold a page at a breakpoint.
      if (vitest.config.watch) return;
      vitest.config.reporters.push(reporter);
    },
  };
}
