import { describe, expect, it } from "vitest";
import { connectorPropertyMeta } from "./connectorPropertyMeta";
import { getPropertyMeta } from "./connector-property-labels.svelte";

describe("getPropertyMeta", () => {
  it("joins a key's words to its category", () => {
    expect(getPropertyMeta("TimezoneOffset")).toMatchObject({
      label: "Timezone offset",
      description: "Hours offset from UTC for timestamp adjustments",
      category: "Advanced",
    });
  });

  it("words the sync interval choices through the count phrases", () => {
    expect(getPropertyMeta("SyncIntervalMinutes").optionLabels).toEqual({
      1: "1 minute",
      5: "5 minutes",
      60: "1 hour",
      240: "4 hours",
    });
  });

  it("finds a camelCase schema key by its PascalCase name", () => {
    expect(getPropertyMeta("syncIntervalMinutes").label).toBe("Sync interval");
  });

  it("labels every key the table holds", () => {
    for (const key of Object.keys(connectorPropertyMeta)) {
      const meta = getPropertyMeta(key);
      expect(meta.label, key).not.toBe("");
      expect(meta.description, key).not.toBe("");
      expect(["General", "Credentials", "Sync", "Advanced"], key).toContain(meta.category);
    }
  });

  it("spells out an unknown key and files it under General", () => {
    expect(getPropertyMeta("someNewKey")).toEqual({
      label: "Some New Key",
      description: "",
      category: "General",
    });
  });

  it("does not read an inherited object key as a property", () => {
    expect(getPropertyMeta("constructor").category).toBe("General");
    expect(getPropertyMeta("toString").description).toBe("");
  });
});
