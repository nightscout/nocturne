import { describe, expect, it } from "vitest";
import { hashOf, screenOf, type Screen } from "./screens.js";
import { QUESTION_IDS } from "./types.js";

const SCREENS: Screen[] = [
  { kind: "front" },
  { kind: "map" },
  { kind: "print" },
  { kind: "complete" },
  { kind: "device" },
  { kind: "step", id: "dexcom+sensor.dexcom-g7/prepare/dexcom-share", stuck: false },
  { kind: "step", id: "nocturne/make-alert-rule", stuck: true },
  { kind: "done", id: "get-ready" },
  ...QUESTION_IDS.map((id) => ({ kind: "question" as const, id })),
];

describe("the address of a screen", () => {
  it.each(SCREENS)("leads back to the screen: $kind $id", (screen) => {
    expect(screenOf(hashOf(screen))).toEqual(screen);
  });

  it("is a copy of a plan for the hash of such a link, and only then", () => {
    for (const hash of ["#copy=plan&glucose=dexcom-g7", "#copy=", "#cop", "#"]) {
      expect(screenOf(hash)).toEqual({ kind: "copy" });
    }
    expect(screenOf("#complete")).toEqual({ kind: "complete" });
    expect(screenOf("#copying")).toEqual({ kind: "front" });
  });

  it("is the front page for a hash that names no screen", () => {
    for (const hash of [
      "#nothing",
      "#glucose/dexcom-g7",
      "#constructor",
      "#step",
      "#step/",
      "#map/x",
    ]) {
      expect(screenOf(hash)).toEqual({ kind: "front" });
    }
  });
});
