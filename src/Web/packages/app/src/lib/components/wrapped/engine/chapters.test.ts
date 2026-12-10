import { describe, expect, it } from "vitest";
import { WrappedSlideKind } from "@nocturne/api-client";
import { chapterTitle } from "./chapter-titles.svelte.js";

describe("chapterTitle", () => {
  it("names the Crew chapter for the crew when the story has a crew slide", () => {
    const slides = [{ kind: WrappedSlideKind.Crew }, { kind: WrappedSlideKind.Lineup }];
    expect(chapterTitle("Crew", slides)).toBe("Your crew");
  });

  it("names the Crew chapter for the setup when it holds only the lineup", () => {
    const slides = [{ kind: WrappedSlideKind.Readings }, { kind: WrappedSlideKind.Lineup }];
    expect(chapterTitle("Crew", slides)).toBe("Your setup");
  });

  it("leaves the other chapters' titles to the chapter", () => {
    expect(chapterTitle("Numbers", [])).toBe("The year in numbers");
  });
});
