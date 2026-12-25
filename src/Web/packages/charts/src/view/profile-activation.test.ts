import { describe, expect, it } from "vitest";
import { profileSpanName } from "./profile-activation.js";

const at = new Date(0);
const span = (percentage: number) => ({
  state: "Summer",
  startTime: at,
  endTime: null,
  displayStart: at,
  displayEnd: at,
  color: "",
  profileActivation: {
    baseProfileName: "Weekday@@@@@1700000000000",
    displayName: "Weekday",
    percentage,
  },
});

describe("profileSpanName", () => {
  it.each([
    [80, "Weekday 80%"],
    [100, "Weekday"],
    [110, "Weekday 110%"],
  ])("names a profile that runs at %s percent", (percentage, name) => {
    expect(profileSpanName(span(percentage), "en-US")).toBe(name);
  });
});
