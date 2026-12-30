import { describe, expect, it } from "vitest";
import { coveredBy, findSourceFacts, onePath } from "./setup-sources.js";

describe("the sources of the setup guide and of setup", () => {
  it("come in one path for each kind of data, a live one before a late one", () => {
    expect(onePath("glucose", ["glooko", "dexcom", "loop"])).toEqual({
      by: "dexcom",
      alternatives: ["glooko", "loop"],
    });
    expect(onePath("insulin", ["dexcom", "glooko"])).toEqual({ by: "glooko", alternatives: [] });
    expect(onePath("glucose", ["prelude", "discord"]).by).toBeNull();
  });

  it("cover nothing that is on a path, and nothing while the glucose is late", () => {
    const paths = { glucose: "glooko", insulin: "glooko", carbs: "glooko" };
    expect(coveredBy("glooko", paths, "glooko")).toBeNull();
    expect(coveredBy("dexcom", paths, null)).toBeNull();
    expect(coveredBy("dexcom", paths, "glooko")).toBe("glooko");
    expect(coveredBy("tidepool", paths, null)).toBe("glooko");
  });

  it("have facts, and nothing else has", () => {
    expect(findSourceFacts("loop")).toEqual({
      role: "app",
      carries: ["glucose", "insulin", "carbs"],
      late: false,
    });
    expect(findSourceFacts("discord")).toBeNull();
  });
});
