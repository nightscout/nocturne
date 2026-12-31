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

  it("uses a connector's own words on its form and the shared words on the others", () => {
    const shared = getPropertyMeta("username");
    const eversense = getPropertyMeta("username", "eversense");

    expect(eversense.description).toContain("Eversense NOW account that follows");
    expect(eversense).toMatchObject({ label: shared.label, category: shared.category });
    expect(getPropertyMeta("username", "Eversense")).toEqual(eversense);
    expect(getPropertyMeta("username", "dexcom")).toEqual(shared);
    expect(getPropertyMeta("server", "eversense").optionLabels).toEqual({
      US: "United States (US)",
      OUS: "Outside the United States (OUS)",
    });
    expect(getPropertyMeta("server", "dexcom")).toEqual(getPropertyMeta("server"));
  });

  it("says when the LibreLinkUp form needs a patient ID", () => {
    expect(getPropertyMeta("patientId", "LibreLinkUp")).toMatchObject({
      label: "Patient ID (optional)",
      description: expect.stringMatching(/data of more than one person, select Show people/),
    });
    expect(getPropertyMeta("patientId", "dexcom")).toEqual(getPropertyMeta("patientId"));
  });

  it("says who can give the CareLink username of a followed person", () => {
    expect(getPropertyMeta("patientId", "carelink").description).toMatch(
      /enter the CareLink username.*That person can give you the username/
    );
  });

  it("says on the Nightscout form alone what an access token is for", () => {
    expect(getPropertyMeta("apiSecret", "nightscout").description).toContain("access token");
    expect(getPropertyMeta("apiSecret", "gluroo")).toEqual(getPropertyMeta("apiSecret"));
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
