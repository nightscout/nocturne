import { spawnSync } from "node:child_process";
import { EventEmitter } from "node:events";
import { createRequire } from "node:module";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import browserConfig from "../vitest.browser.config.ts?raw";
import { hungRun, QUIET_LIMIT_MS } from "./hung-run.js";

const file = (name) => ({ moduleId: `/app/src/${name}` });
const test = (name, fullName) => ({ module: file(name), fullName });

function fakePage({ frozen = false } = {}) {
  return Object.assign(new EventEmitter(), {
    evaluate: () => (frozen ? new Promise(() => {}) : Promise.resolve(true)),
  });
}

function start({ pages = [], watch = false } = {}) {
  const log = vi.fn();
  const exit = vi.fn();
  const reporters = [];
  const provider = { pages: new Map(pages.entries()) };
  hungRun({ log, exit }).configureVitest({
    vitest: { config: { root: "/app", reporters, watch }, projects: [{ browser: { provider } }] },
  });
  return { reporter: reporters[0], provider, exit, said: () => log.mock.calls.flat().join("\n") };
}

const quiet = (ms = QUIET_LIMIT_MS + 10_000) => vi.advanceTimersByTimeAsync(ms);

describe("a browser run that reports nothing", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubEnv("GITHUB_ACTIONS", "false");
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllEnvs();
  });

  it("fails and names the files that did not finish, with the last test each reported", async () => {
    const { reporter, exit, said } = start();
    reporter.onTestRunStart(["a", "b", "c", "d", "e"].map(file));
    for (const name of ["a", "b", "c", "d"]) reporter.onTestModuleQueued(file(name));
    reporter.onTestModuleCollected(file("b"));
    reporter.onTestCaseReady(test("c", "chart > draws"));
    reporter.onTestCaseResult(test("d", "chart > hides"));
    reporter.onTestCaseReady(test("a", "x"));
    reporter.onTestModuleEnd(file("a"));
    await quiet();

    expect(exit).toHaveBeenCalledExactlyOnceWith(1);
    expect(said().split("\n").slice(1)).toEqual([
      "  src/b: no test reported yet",
      '  src/c: last reported in "chart > draws"',
      '  src/d: last reported after "chart > hides"',
      "  and 1 more that did not start",
    ]);
  });

  it("names the files left when none of them started", async () => {
    const { reporter, said } = start();
    reporter.onTestRunStart([file("a"), file("b")]);
    reporter.onTestModuleQueued(file("a"));
    reporter.onTestModuleEnd(file("a"));
    await quiet();

    expect(said().split("\n").slice(1)).toEqual(["  src/b: did not start"]);
  });

  it.each([
    ["onTestModuleQueued", file("a")],
    ["onTestModuleCollected", file("a")],
    ["onTestCaseReady", test("a", "x")],
    ["onTestCaseResult", test("a", "x")],
    ["onTestModuleEnd", file("a")],
  ])("goes on after %s", async (event, subject) => {
    const { reporter, exit } = start();
    reporter.onTestRunStart([file("a"), file("b")]);
    await quiet(QUIET_LIMIT_MS - 1);
    reporter[event](subject);
    await quiet(QUIET_LIMIT_MS - 1);
    expect(exit).not.toHaveBeenCalled();
    await quiet();
    expect(exit).toHaveBeenCalledOnce();
  });

  it("does not end a run that finished, nor one somebody watches", async () => {
    const { reporter, exit } = start();
    reporter.onTestRunStart([file("a")]);
    reporter.onTestRunEnd();
    await quiet();
    expect(exit).not.toHaveBeenCalled();
    expect(start({ watch: true }).reporter).toBeUndefined();
  });

  it("tells a page that waits, with its open requests, from a frozen one", async () => {
    const waits = fakePage();
    const frozen = fakePage({ frozen: true });
    const { reporter, said } = start({ pages: [waits, frozen] });
    reporter.onTestRunStart([file("a")]);
    const request = (url) => ({ method: () => "GET", url: () => url });
    const [answered, refused, open] = ["/answered", "/refused", "/open"].map(request);
    for (const sent of [answered, refused, open]) waits.emit("request", sent);
    waits.emit("requestfinished", answered);
    waits.emit("requestfailed", refused);
    await quiet();

    expect(said()).toContain("the page answers");
    expect(said()).toContain("GET /open");
    expect(said()).not.toMatch(/answered|refused/);
    expect(said()).toContain("the page is frozen");
  });
});

it("sees a page that opened after the last report", async () => {
  vi.useFakeTimers();
  const { reporter, provider, said } = start();
  reporter.onTestRunStart([file("a")]);
  provider.pages.set("late", fakePage({ frozen: true }));
  await quiet();
  vi.useRealTimers();

  expect(said()).toContain("the page is frozen");
});

describe("in Vitest itself", () => {
  const app = fileURLToPath(new URL("..", import.meta.url));

  it("stops a run whose file never loads, whatever reporter was asked for", () => {
    const vitest = join(
      createRequire(import.meta.url).resolve("vitest/package.json"),
      "..",
      "vitest.mjs"
    );
    const args = [
      "--run",
      "--reporter=dot",
      "--config",
      "tools/fixtures/hung-run/vitest.config.js",
    ];
    const run = spawnSync(process.execPath, [vitest, ...args], {
      cwd: app,
      encoding: "utf8",
      timeout: 25_000,
    });

    expect(run.stderr).toContain("never-loads.fixture.js: loading the file");
    expect(run.status).toBe(1);
  }, 30_000);

  it("guards the browser suite", () => {
    expect(browserConfig).toMatch(/^ {4}hungRun\(\),$/m);
  });
});
