import { describe, expect, it } from "vitest";
import { fromLocalInput, toLocalInput } from "./local-input";

describe("the value of a time field", () => {
  it("reads back to the minute it shows", () => {
    const time = "2026-12-20T07:31:45.000Z";
    expect(fromLocalInput(toLocalInput(time))).toBe("2026-12-20T07:31:00.000Z");
  });

  it("is empty for no time, and an empty or unfinished one is no time", () => {
    expect(toLocalInput(undefined)).toBe("");
    expect(fromLocalInput("")).toBeUndefined();
    expect(fromLocalInput("2026-12-")).toBeUndefined();
  });
});
