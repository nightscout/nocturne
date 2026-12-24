import { describe, expect, it } from "vitest";
import { profileSpanName } from "./profile-activation.js";

const at = new Date(0);
const span = (percentage: number) => ({
  state: "Rhys",
  startTime: at,
  endTime: null,
  displayStart: at,
  displayEnd: at,
  color: "",
  profileActivation: { baseProfileName: "Rhys", percentage },
});

describe("profileSpanName", () => {
  it.each([
    [80, "Rhys 80%"],
    [100, "Rhys"],
    [110, "Rhys 110%"],
  ])("names a profile that runs at %s percent", (percentage, name) => {
    expect(profileSpanName(span(percentage), "en-US")).toBe(name);
  });
});
