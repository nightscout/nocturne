import { describe, expect, it, vi } from "vitest";
import { DataSourceKind, type DataSourceLabel } from "@nocturne/api-client";

const query = vi.hoisted(() => ({ current: undefined as unknown }));

vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getDataSourceLabels: () => query,
}));

const { dataSourceDisplayName, dataSourceKindLabel, getDataSourceDisplayName } =
  await import("./data-source-display.svelte");

const served: DataSourceLabel[] = [
  { id: "carelink-connector", brandName: "CareLink" },
  { id: "minimed-connector", brandName: "CareLink" },
  { id: "xdrip", brandName: "xDrip+" },
  { id: "mongodb-import", kind: DataSourceKind.MongoDbImport },
  { id: "manual", kind: DataSourceKind.ManualEntry },
];

describe("dataSourceKindLabel", () => {
  it.each(Object.values(DataSourceKind))("words the served kind %s", (kind) => {
    const label = dataSourceKindLabel(kind);
    expect(label).toMatch(/^[A-Z]/);
  });

  it("gives every kind its own label", () => {
    const labels = Object.values(DataSourceKind).map(dataSourceKindLabel);
    expect(new Set(labels).size).toBe(labels.length);
  });
});

describe("dataSourceDisplayName", () => {
  it.each([
    ["carelink-connector", "CareLink"],
    ["minimed-connector", "CareLink"],
    ["xdrip", "xDrip+"],
  ])("shows the served brand name of %s", (source, name) => {
    expect(dataSourceDisplayName(source, served)).toBe(name);
  });

  it("words the kind of a source with no brand", () => {
    expect(dataSourceDisplayName("mongodb-import", served)).toBe("MongoDB import");
    expect(dataSourceDisplayName("manual", served)).toBe("Manual entry");
  });

  it("compares the id without case", () => {
    expect(dataSourceDisplayName("XDRIP", served)).toBe("xDrip+");
    expect(dataSourceDisplayName("MongoDB-Import", served)).toBe("MongoDB import");
  });

  it("title-cases an id the catalogue does not hold", () => {
    expect(dataSourceDisplayName("some-new-source", served)).toBe("Some New Source");
  });

  it("title-cases every id while the catalogue has not loaded", () => {
    expect(dataSourceDisplayName("some-new-source", undefined)).toBe("Some New Source");
  });

  it("gives null for no source", () => {
    expect(dataSourceDisplayName(null, served)).toBeNull();
    expect(dataSourceDisplayName(undefined, served)).toBeNull();
    expect(dataSourceDisplayName("", served)).toBeNull();
  });
});

describe("getDataSourceDisplayName", () => {
  it("reads the served catalogue once it has loaded", () => {
    query.current = undefined;
    expect(getDataSourceDisplayName("xdrip")).toBe("Xdrip");

    query.current = served;
    expect(getDataSourceDisplayName("xdrip")).toBe("xDrip+");
  });
});
