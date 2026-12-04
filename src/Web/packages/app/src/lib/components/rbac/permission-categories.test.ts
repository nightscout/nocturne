import { describe, expect, it } from "vitest";
import { PermissionAtom } from "@nocturne/api-client";
import { permissionGroups } from "./permission-categories.svelte";

const knownAtoms = new Set<string>(Object.values(PermissionAtom));

describe("permission categories", () => {
  it("offers only atoms the backend knows", () => {
    const emitted = permissionGroups().flatMap((group) =>
      group.categories.flatMap((cat) => cat.levels.flatMap((level) => level.atoms)),
    );

    expect(emitted.length).toBeGreaterThan(0);
    expect(emitted.filter((atom) => !knownAtoms.has(atom))).toEqual([]);
  });

  it("lets a role give each tier of data source access", () => {
    const record = permissionGroups().find(
      (group) => group.header === "Patient record"
    );
    const sources = record?.categories.find(
      (cat) => cat.name === "Data sources"
    );

    expect(sources?.levels.map((level) => level.atoms)).toEqual([
      [],
      ["connectors.read"],
      ["connectors.read", "connectors.readwrite"],
    ]);
  });
});
