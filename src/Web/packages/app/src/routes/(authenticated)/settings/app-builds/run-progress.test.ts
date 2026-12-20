import { describe, expect, it } from "vitest";
import { AppBuildRunState } from "#lib/api/index.js";
import { isInProgress, MAX_FACTOR, NEW_RUN_MS, pollDelayMs, SLOW_FACTOR } from "./run-progress.js";

const NOW = Date.parse("2026-12-01T12:00:00Z");
const POLL = 10_000;
const at = (msAgo: number) => new Date(NOW - msAgo).toISOString();
const run = (state: AppBuildRunState, changedMsAgo = 3_600_000, createdMsAgo = 3_600_000) => ({
  state,
  createdAt: at(createdMsAgo),
  updatedAt: at(changedMsAgo),
});
const delay = (runs: Parameters<typeof pollDelayMs>[0]["runs"], failures = 0, expecting = false) =>
  pollDelayMs({ runs, expecting, pollMs: POLL, now: NOW, failures });

describe("build run polling", () => {
  it("counts only a run that waits or runs as in progress", () => {
    expect(Object.values(AppBuildRunState).filter(isInProgress)).toEqual([
      AppBuildRunState.Queued,
      AppBuildRunState.Running,
    ]);
    expect(isInProgress(undefined)).toBe(false);
  });

  it("does not read when no run is in progress", () => {
    expect(delay([])).toBeUndefined();
    expect(delay([undefined])).toBeUndefined();
    for (const state of [
      AppBuildRunState.Succeeded,
      AppBuildRunState.Failed,
      AppBuildRunState.Cancelled,
    ]) {
      expect(delay([run(state, 0, 0)])).toBeUndefined();
      expect(delay([run(state, 0, 0)], 3)).toBeUndefined();
    }
  });

  it("reads a run GitHub ended without saying how at the slow rate, however new", () => {
    expect(delay([run(AppBuildRunState.Unknown, 0, 0)])).toBe(POLL * SLOW_FACTOR);
    expect(delay([run(AppBuildRunState.Unknown)])).toBe(POLL * SLOW_FACTOR);
    expect(delay([run(AppBuildRunState.Unknown), run(AppBuildRunState.Succeeded)])).toBe(
      POLL * SLOW_FACTOR
    );
    expect(delay([run(AppBuildRunState.Unknown), run(AppBuildRunState.Running)])).toBe(POLL);
    expect(delay([run(AppBuildRunState.Unknown)], 9)).toBe(POLL * MAX_FACTOR);
  });

  it("reads a run that runs at the usual rate, however old", () => {
    expect(delay([run(AppBuildRunState.Running)])).toBe(POLL);
    expect(delay([run(AppBuildRunState.Succeeded), run(AppBuildRunState.Running)])).toBe(POLL);
  });

  it("reads a run that waits at the usual rate until five minutes after its last change", () => {
    expect(delay([run(AppBuildRunState.Queued, 0, 0)])).toBe(POLL);
    expect(delay([run(AppBuildRunState.Queued, NEW_RUN_MS - 1)])).toBe(POLL);
    expect(delay([run(AppBuildRunState.Queued, NEW_RUN_MS)])).toBe(POLL * SLOW_FACTOR);
    expect(delay([run(AppBuildRunState.Queued)])).toBe(POLL * SLOW_FACTOR);
  });

  it("times a waiting run from the later of its two dates, and reads one with no date slowly", () => {
    expect(delay([run(AppBuildRunState.Queued, 3_600_000, 1000)])).toBe(POLL);
    expect(delay([{ state: AppBuildRunState.Queued, createdAt: at(1000) }])).toBe(POLL);
    expect(delay([{ state: AppBuildRunState.Queued }])).toBe(POLL * SLOW_FACTOR);
    expect(delay([{ state: AppBuildRunState.Queued, updatedAt: "not a date" }])).toBe(
      POLL * SLOW_FACTOR
    );
  });

  it("uses the faster rate when two answers about one run differ", () => {
    expect(delay([run(AppBuildRunState.Queued), run(AppBuildRunState.Running)])).toBe(POLL);
    expect(delay([run(AppBuildRunState.Succeeded), run(AppBuildRunState.Queued)])).toBe(
      POLL * SLOW_FACTOR
    );
  });

  it("reads at the usual rate while a run is expected", () => {
    expect(delay([], 0, true)).toBe(POLL);
    expect(delay([run(AppBuildRunState.Queued)], 0, true)).toBe(POLL);
  });

  it("doubles the wait for each read in a row that failed, to a limit", () => {
    const waits = [0, 1, 2, 3, 4, 5, 6, 50].map((failures) =>
      delay([run(AppBuildRunState.Running)], failures)
    );
    expect(waits).toEqual([
      POLL,
      POLL * 2,
      POLL * 4,
      POLL * 8,
      POLL * 16,
      POLL * MAX_FACTOR,
      POLL * MAX_FACTOR,
      POLL * MAX_FACTOR,
    ]);
    expect(delay([run(AppBuildRunState.Queued)], 1)).toBe(POLL * SLOW_FACTOR * 2);
    expect(delay([run(AppBuildRunState.Queued)], 9)).toBe(POLL * MAX_FACTOR);
    expect(delay([], 9, true)).toBe(POLL * MAX_FACTOR);
  });
});
