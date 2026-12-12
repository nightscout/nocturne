import { describe, expect, it } from "vitest";
import { createDefaultElement } from "./factories";
import { ELEMENT_INFO, type ClockElementType } from "./types";

const types = Object.keys(ELEMENT_INFO) as ClockElementType[];

describe("createDefaultElement", () => {
  it.each(types)(
    "sets no hours, minutes ahead or chart config on a %s, so it reads the served defaults",
    (type) => {
      const element = createDefaultElement(type);

      expect(element.hours).toBeUndefined();
      expect(element.minutesAhead).toBeUndefined();
      expect(element.chartConfig).toBeUndefined();
    }
  );

  it("gives a chart its size", () => {
    expect(createDefaultElement("chart")).toMatchObject({ width: 400, height: 200 });
  });

  it("gives a tracker element the fields it needs to show", () => {
    expect(createDefaultElement("tracker")).toMatchObject({
      show: ["name", "remaining"],
      visibilityThreshold: "always",
    });
  });
});
