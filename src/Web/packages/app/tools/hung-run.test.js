import { EventEmitter } from "node:events";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { hungRun, QUIET_LIMIT_MS } from "./hung-run.js";

const file = (name) => ({ moduleId: `/app/src/${name}` });
const test = (name, fullName) => ({ module: file(name), fullName });

/** A page that answers unless `frames` says what its busy script is. */
function fakePage(frames) {
  const session = Object.assign(new EventEmitter(), {
    send: async (method) => {
      if (method === "Debugger.pause") session.emit("Debugger.paused", { callFrames: frames });
    },
  });
  return Object.assign(new EventEmitter(), {
    evaluate: () => (frames ? new Promise(() => {}) : Promise.resolve(true)),
    context: () => ({ newCDPSession: async () => session }),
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
  return { reporter: reporters[0], exit, said: () => log.mock.calls.flat().join("\n") };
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

  it("fails and names the files that did not finish, with the test each was in", async () => {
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
      "  src/b: before its first test",
      '  src/c: in "chart > draws"',
      '  src/d: after "chart > hides"',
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

  it("tells a page that waits, with its open requests, from a frozen one, with its stack", async () => {
    const waits = fakePage();
    const frozen = fakePage([
      { functionName: "spin", url: "/src/loop.ts", location: { lineNumber: 6 } },
    ]);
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
    expect(said()).toContain("frozen, in\n      at spin (/src/loop.ts:7)");
  });
});
