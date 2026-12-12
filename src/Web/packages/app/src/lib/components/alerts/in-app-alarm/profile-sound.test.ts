import { describe, expect, it } from "vitest";
import { withSound } from "./profile-sound";

const profile = { id: "p", name: "Low", audio: { enabled: true, soundId: "chime" } };

describe("withSound", () => {
  it("names the chosen sound", () => {
    expect(withSound(profile, "bell").audio).toEqual({ enabled: true, soundId: "bell" });
  });

  it.each(["", "  "])("saves %j as no sound chosen", (blank) => {
    const { audio } = withSound(profile, blank);
    expect(audio.soundId).toBeUndefined();
    expect(JSON.parse(JSON.stringify(audio))).not.toHaveProperty("soundId");
  });

  it("keeps the rest of the profile", () => {
    expect(withSound(profile, "").id).toBe("p");
    expect(withSound(profile, "").audio.enabled).toBe(true);
  });
});
