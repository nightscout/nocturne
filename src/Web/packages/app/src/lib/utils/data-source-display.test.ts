import { beforeEach, describe, expect, it, vi } from "vitest";
import { DataSourceKind, type DataSourceLabel } from "@nocturne/api-client";

const pageState = vi.hoisted(() => ({ data: {} as { dataSourceLabels?: unknown } }));

vi.mock("$app/state", () => ({ page: pageState }));

const {
  connectionStreamName,
  dataSourceDisplayName,
  dataSourceKindLabel,
  getDataSourceDisplayName,
  uploadingAppName,
} = await import("./data-source-display.svelte");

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

describe("connectionStreamName", () => {
  it("shows the device string first", () => {
    expect(
      connectionStreamName({
        device: "pump-42",
        kind: DataSourceKind.Demo,
        name: "Pump 42",
        key: "demo-service",
      })
    ).toBe("pump-42");
  });

  it("words the kind of a stream with no device", () => {
    expect(
      connectionStreamName({ kind: DataSourceKind.Demo, name: "Demo Service", key: "demo-service" })
    ).toBe("Demo");
  });

  it("shows the served name of a branded stream with no device", () => {
    expect(connectionStreamName({ name: "Tandem Source", key: "tconnectsync-connector" })).toBe(
      "Tandem Source"
    );
  });
});

describe("uploadingAppName", () => {
  beforeEach(() => {
    pageState.data = {
      dataSourceLabels: [
        { id: "aaps", brandName: "AndroidAPS", appSignatures: ["openaps://androidaps", "aaps"] },
        { id: "openaps", brandName: "OpenAPS", appSignatures: ["openaps"] },
        { id: "loop", brandName: "Loop", appSignatures: ["loop"] },
        { id: "spike", brandName: "Spike", appSignatures: [] },
        { id: "nightscout-connector", brandName: "Nightscout" },
        { id: "manual", kind: DataSourceKind.ManualEntry },
        { id: "api-client", kind: DataSourceKind.ApiClient },
      ],
    };
  });

  it.each([
    [{ dataSource: "Spike" }, "Spike"],
    [{ dataSource: "api-client" }, "API client"],
    [{ dataSource: "some-new-app" }, "Some New App"],
    [{ device: "loop://iPhone" }, "Loop"],
    [{ app: "AAPS", device: "Mom" }, "AndroidAPS"],
    [{ device: "openaps://AndroidAPS" }, "AndroidAPS"],
    [{ device: "openaps://phone" }, "OpenAPS"],
    [{ dataSource: "nightscout-connector", device: "loop://iPhone" }, "Loop"],
  ])("names the app behind %o", (record, name) => {
    expect(uploadingAppName(record)).toBe(name);
  });

  it.each([
    [{}],
    [{ device: "Mom" }],
    [{ device: "Loopy" }],
    [{ dataSource: "manual", device: "Mom" }],
    [{ dataSource: "nightscout-connector", device: "Mom" }],
  ])("is null for %o", (record) => {
    expect(uploadingAppName(record)).toBeNull();
  });

  it("names nobody while the catalogue has not loaded", () => {
    pageState.data = { dataSourceLabels: [] };
    expect(uploadingAppName({ dataSource: "nightscout-connector" })).toBeNull();
  });
});
