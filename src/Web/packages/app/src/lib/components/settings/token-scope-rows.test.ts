import { describe, expect, it } from "vitest";
import type { DirectGrantScopeOptions } from "@nocturne/api-client";
import { rowState } from "./token-scope-rows";

const tiers = (read: string, readwrite: string) => [
  { value: "none", label: "No access", atoms: [] },
  { value: "read", label: "Read", atoms: [read] },
  { value: "readwrite", label: "Read & write", atoms: [read, readwrite] },
];

const glucose = tiers("glucose.read", "glucose.readwrite");
const health = tiers("health.read", "health.readwrite");

const coverage = [
  { scope: "health.read", covers: ["glucose.read", "treatments.read"] },
  {
    scope: "health.readwrite",
    covers: ["glucose.read", "glucose.readwrite", "health.read"],
  },
  { scope: "glucose.readwrite", covers: ["glucose.read"] },
];
const all = [
  "glucose.read",
  "glucose.readwrite",
  "health.read",
  "health.readwrite",
];
const options = (delegableScopes = all): DirectGrantScopeOptions => ({
  delegableScopes,
  coverage,
});

const blocks = (state: ReturnType<typeof rowState>) =>
  state.choices.map((c) => c.block);

describe("rowState", () => {
  it("raises a row to what a selected parent covers and blocks the levels below it", () => {
    const state = rowState(
      glucose,
      ["health.read", "sharing.readwrite"],
      options()
    );

    expect(state.shown.value).toBe("read");
    expect(blocks(state)).toEqual(["parent", undefined, undefined]);
    expect(state.coveredBy).toEqual(["health.read"]);
    expect(state.locked).toBe(false);
  });

  it("keeps a row's own level when it is above what the parent covers", () => {
    const state = rowState(
      glucose,
      ["health.read", "glucose.read", "glucose.readwrite"],
      options()
    );

    expect(state.shown.value).toBe("readwrite");
    expect(blocks(state)).toEqual(["parent", undefined, undefined]);
  });

  it("locks a row whose top level the parent covers", () => {
    const state = rowState(glucose, ["health.readwrite"], options());

    expect(state.shown.value).toBe("readwrite");
    expect(blocks(state)).toEqual(["parent", "parent", undefined]);
    expect(state.locked).toBe(true);
  });

  it("shows a row's own level with nothing blocked when no parent is selected", () => {
    const state = rowState(glucose, ["glucose.read"], options());

    expect(state.shown.value).toBe("read");
    expect(blocks(state)).toEqual([undefined, undefined, undefined]);
    expect(state.coveredBy).toEqual([]);
  });

  it("reads a row's own scope by what it covers without treating it as a parent", () => {
    const state = rowState(health, ["health.readwrite"], options());

    expect(state.shown.value).toBe("readwrite");
    expect(state.coveredBy).toEqual([]);
    expect(state.locked).toBe(false);
  });

  it("blocks a level with a scope the caller may not delegate", () => {
    const state = rowState(glucose, [], options(["glucose.read"]));

    expect(blocks(state)).toEqual([undefined, undefined, "ceiling"]);
    expect(state.refused).toBe(false);
    expect(state.locked).toBe(false);
  });

  it("refuses and locks a row the caller may not delegate at any level", () => {
    const state = rowState(glucose, [], options([]));

    expect(state.refused).toBe(true);
    expect(state.locked).toBe(true);
  });

  it("leaves no access open on a refused row that already holds a level", () => {
    const state = rowState(glucose, ["glucose.read"], options([]));

    expect(state.shown.value).toBe("read");
    expect(state.refused).toBe(true);
    expect(state.locked).toBe(false);
  });
});
