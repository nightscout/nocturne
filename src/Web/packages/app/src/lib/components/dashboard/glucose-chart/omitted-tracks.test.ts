import { describe, expect, it } from "vitest";
import { omittedTracks } from "./omitted-tracks";

describe("omittedTracks", () => {
  it.each([
    [[], []],
    [["glucose.read", "food.read"], []],
    [["treatments.read"], ["basal", "iob", "cob", "bolus", "carbs", "overrideSpans"]],
    [["sleep.read"], []],
    [
      ["devices.read", "therapy.read"],
      ["pumpModes", "profileSpans"],
    ],
  ])("leaves out the buttons with no data without %j", (withheld, omitted) => {
    expect(omittedTracks(withheld)).toEqual(omitted);
  });

  it("leaves out the activities once neither the spans nor the sleep are served", () => {
    expect(omittedTracks(["treatments.read", "sleep.read"])).toContain("activitySpans");
  });
});
