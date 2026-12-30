import { describe, expect, it } from "vitest";
import { hashOf, screenOf, type Screen } from "./screens.js";
import { QUESTION_IDS } from "./types.js";

const SCREENS: Screen[] = [
  { kind: "front" },
  { kind: "map" },
  ...QUESTION_IDS.map((id) => ({ kind: "question" as const, id })),
];

describe("the address of a screen", () => {
  it.each(SCREENS)("leads back to the screen: $kind $id", (screen) => {
    expect(screenOf(hashOf(screen))).toEqual(screen);
  });

  it("is the front page for a hash that names no screen", () => {
    for (const hash of ["#", "#nothing", "#glucose/dexcom-g7", "#constructor"]) {
      expect(screenOf(hash)).toEqual({ kind: "front" });
    }
  });
});
