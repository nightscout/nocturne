import { readFileSync } from "node:fs";
import { describe, expect, it, vi } from "vitest";
import {
  KNOWN_OAUTH_CLIENTS,
  type KnownOAuthClient,
} from "@nocturne/api-client/known-oauth-clients";
import { scopeCategories, type ScopeCategory } from "@nocturne/app/constants/scope-labels.svelte";
import { KNOWN_CLIENT_REASONS } from "./known-client-reasons";
import { knownClientTable, reasonParts } from "./known-client-rows";

vi.mock("$app/env", () => ({ browser: false, building: false, dev: false, version: "test" }));

const client = (typicalScopes: string[]): KnownOAuthClient[] => [
  { softwareId: "test.app", displayName: "Test", typicalScopes },
];

const guide = readFileSync(
  new URL("../../../content/docs/connecting-apps/aid-app-keys.svx", import.meta.url),
  "utf8"
);

describe("the guide", () => {
  const rendered = [...guide.matchAll(/<KnownClientScopeTable softwareId="([^"]+)"/g)].map(
    (m) => m[1]
  );

  it("renders a table for every client that has sentences, and only those", () => {
    expect(rendered.length).toBeGreaterThan(0);
    expect([...rendered].sort()).toEqual(Object.keys(KNOWN_CLIENT_REASONS).sort());
  });

  it.each(rendered)(
    "has a sentence for each typical scope of %s and none without one",
    (softwareId) => {
      const { rows } = knownClientTable(softwareId);

      expect(rows.length).toBeGreaterThan(0);
      expect(KNOWN_OAUTH_CLIENTS.some((c) => c.softwareId === softwareId)).toBe(true);
    }
  );
});

describe("knownClientTable", () => {
  it("shows the read level for a read scope and the higher level when both are held", () => {
    const { rows } = knownClientTable(
      "test.app",
      { "glucose.read": "a", "treatments.read": "b" },
      client(["glucose.read", "treatments.read", "treatments.readwrite"])
    );

    expect(rows.map((r) => r.level)).toEqual(["Read", "Read & write"]);
  });

  it("does not list a row for a scope the client does not hold", () => {
    const { rows } = knownClientTable(
      "test.app",
      { "glucose.read": "a" },
      client(["glucose.readwrite"])
    );

    expect(rows.map((r) => r.permission)).toEqual(["Blood glucose"]);
  });

  it("keys sentences by scope, so a translated row name does not matter", () => {
    const translated: ScopeCategory[] = scopeCategories().map((c) => ({
      ...c,
      label: `translated ${c.label}`,
    }));

    const { rows } = knownClientTable(
      "test.app",
      { "glucose.read": "a" },
      client(["glucose.readwrite"]),
      translated
    );

    expect(rows).toEqual([
      { permission: "translated Blood glucose", level: "Read & write", reason: "a" },
    ]);
  });

  it("shows a full-access row for the scope the level itself holds, not its implied scopes", () => {
    const { rows } = knownClientTable(
      "test.app",
      { "audit.manage": "a" },
      client(["audit.manage"])
    );

    expect(rows.map((r) => [r.permission, r.level])).toEqual([
      ["Manage audit settings", "Full access"],
    ]);
  });

  it("splits a sentence into text and code at its backticks", () => {
    expect(reasonParts("Uploads to `/api/v1/entries` now.")).toEqual([
      { text: "Uploads to ", code: false },
      { text: "/api/v1/entries", code: true },
      { text: " now.", code: false },
    ]);
  });

  it("fails for a row that has no sentence", () => {
    expect(() => knownClientTable("test.app", {}, client(["glucose.readwrite"]))).toThrow(
      /glucose\.read/
    );
  });

  it("fails for a sentence that has no row", () => {
    expect(() =>
      knownClientTable(
        "test.app",
        { "glucose.read": "a", "sleep.read": "b" },
        client(["glucose.readwrite"])
      )
    ).toThrow(/sleep\.read/);
  });

  it("fails for a scope that no dialog row sets", () => {
    expect(() =>
      knownClientTable(
        "test.app",
        { "glucose.read": "a" },
        client(["glucose.readwrite", "unknown.scope"])
      )
    ).toThrow(/unknown\.scope/);
  });

  it("fails for a client that is not known", () => {
    expect(() => knownClientTable("no.such.app", {})).toThrow(/no.such.app/);
  });
});
