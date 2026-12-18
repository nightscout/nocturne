import { BUILT_IN_SOUND_IDS } from "./alarm-sound-ids";
import { describe, expect, it } from "vitest";
import {
  builtInSoundDescription,
  builtInSoundName,
  customSoundNotice,
} from "./alarm-sound-labels.svelte";

describe("alarm sound labels", () => {
  it("names and describes every built-in sound", () => {
    for (const id of BUILT_IN_SOUND_IDS) {
      expect(builtInSoundName(id), id).toMatch(/\S/);
      expect(builtInSoundDescription(id), id).toMatch(/\S/);
    }
    expect(builtInSoundName("alarm-urgent")).toBe("Urgent Alarm");
    expect(builtInSoundDescription("bell")).toBe("Bell ring");
  });

  it("gives a custom sound one notice", () => {
    expect(customSoundNotice()).toEqual({ title: "Alarm", body: "Custom alarm sound" });
  });
});
