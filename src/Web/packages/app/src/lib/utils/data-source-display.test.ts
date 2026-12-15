import { describe, expect, it, vi } from "vitest";
import { DataSourceKind, type DataSourceLabel } from "@nocturne/api-client";

const pageState = vi.hoisted(() => ({ data: {} as { dataSourceLabels?: unknown } }));

vi.mock("$app/state", () => ({ page: pageState }));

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
  it("reads the catalogue the root layout load served", () => {
    pageState.data = { dataSourceLabels: [] };
    expect(getDataSourceDisplayName("xdrip")).toBe("Xdrip");

    pageState.data = { dataSourceLabels: served };
    expect(getDataSourceDisplayName("xdrip")).toBe("xDrip+");
  });

  it("title-cases when the page carries no catalogue", () => {
    pageState.data = {};
    expect(getDataSourceDisplayName("xdrip")).toBe("Xdrip");
  });
});
