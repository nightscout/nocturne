import { describe, expect, it } from "vitest";
import { getDataSourceDisplayName } from "./data-source-display";

describe("getDataSourceDisplayName", () => {
  it.each([
    ["mongodb-import", "MongoDB import"],
    ["nightscout-api-import", "Nightscout import"],
    ["NIGHTSCOUT-API-IMPORT", "Nightscout import"],
  ])("names the import source %s", (source, name) => {
    expect(getDataSourceDisplayName(source)).toBe(name);
  });

  it("title-cases a source it has no name for", () => {
    expect(getDataSourceDisplayName("some-new-source")).toBe("Some New Source");
  });

  it("gives null for no source", () => {
    expect(getDataSourceDisplayName(null)).toBeNull();
    expect(getDataSourceDisplayName(undefined)).toBeNull();
  });
});
