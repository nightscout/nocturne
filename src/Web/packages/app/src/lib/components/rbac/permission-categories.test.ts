import { describe, expect, it } from "vitest";
import { PermissionAtom } from "@nocturne/api-client";
import { levelsOf, permissionGroups, rowState, withLevel } from "./permission-categories.svelte";
import { scopeCategories } from "#lib/constants/scope-labels.svelte.js";

const knownAtoms = new Set<string>(Object.values(PermissionAtom));

describe("permission categories", () => {
  it("offers only atoms the backend knows", () => {
    const emitted = permissionGroups().flatMap((group) =>
      group.categories.flatMap((cat) => cat.levels.flatMap((level) => level.atoms))
    );

    expect(emitted.length).toBeGreaterThan(0);
    expect(emitted.filter((atom) => !knownAtoms.has(atom))).toEqual([]);
  });

  it("lets a role give each tier of data source access", () => {
    const record = permissionGroups().find((group) => group.header === "Patient record");
    const sources = record?.categories.find((cat) => cat.name === "Data sources");

    expect(sources?.levels.map((level) => level.atoms)).toEqual([
      [],
      ["connectors.read"],
      ["connectors.read", "connectors.readwrite"],
    ]);
  });
});

/** The levels of the row that sets `scope`. */
const levels = (scope: string) =>
  levelsOf(
    scopeCategories().find((cat) => [cat.read, cat.readwrite, cat.full].some((s) => s === scope))!
  );
const blocks = (state: ReturnType<typeof rowState>) => state.choices.map((c) => c.block);

describe("rowState", () => {
  it("raises a row to what another row covers, names it, and blocks the levels below", () => {
    const state = rowState(levels("glucose.read"), ["health.read", "sharing.readwrite"]);

    expect(state.shown.value).toBe("read");
    expect(blocks(state)).toEqual(["parent", undefined, undefined]);
    expect(state.coveredBy).toBe("All health data");
    expect(state.coveredInFull).toBe(false);
  });

  it("keeps a row's own level when it is above what the other row covers", () => {
    const state = rowState(levels("glucose.read"), ["health.read", "glucose.readwrite"]);

    expect(state.shown.value).toBe("readwrite");
    expect(blocks(state)).toEqual(["parent", undefined, undefined]);
  });

  it("covers a row in full when another row gives its highest level", () => {
    const state = rowState(levels("connectors.read"), ["tenant.settings", "connectors.read"]);

    expect(state.shown.value).toBe("readwrite");
    expect(blocks(state)).toEqual(["parent", "parent", undefined]);
    expect(state.coveredBy).toBe("Site settings");
    expect(state.coveredInFull).toBe(true);
  });

  it("reads a row's own scope by what it covers, and as no other row", () => {
    const state = rowState(levels("glucose.read"), ["glucose.readwrite"]);

    expect(state.shown.value).toBe("readwrite");
    expect(blocks(state)).toEqual([undefined, undefined, undefined]);
    expect(state.coveredBy).toBeUndefined();
    expect(state.coveredInFull).toBe(false);
  });

  it("blocks a level that the caller refuses", () => {
    const state = rowState(levels("glucose.read"), [], (level) => level.value === "readwrite");

    expect(blocks(state)).toEqual([undefined, undefined, "refused"]);
    expect(state.shown.value).toBe("none");
  });
});

describe("withLevel", () => {
  it("replaces the scopes of the row only", () => {
    const held = ["glucose.readwrite", "tenant.settings"];

    expect(withLevel(levels("glucose.read"), held, "read")).toEqual([
      "tenant.settings",
      "glucose.read",
    ]);
    expect(withLevel(levels("glucose.read"), held, "none")).toEqual(["tenant.settings"]);
  });
});
