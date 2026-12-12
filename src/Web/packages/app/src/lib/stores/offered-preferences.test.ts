import { describe, expect, it } from "vitest";
import type { UserDisplayPreferences } from "@nocturne/api-client";
import { withOfferedPredictionMinutes } from "./offered-preferences";

const offered = [15, 30, 60];

const prefs = (minutes: number | undefined): UserDisplayPreferences => ({
  glucoseUnits: "mmol",
  prediction: { enabled: true, minutes, displayMode: "cone" },
});

describe("withOfferedPredictionMinutes", () => {
  it("keeps a horizon the API offers", () => {
    const sent = prefs(60);

    expect(withOfferedPredictionMinutes(sent, offered)).toBe(sent);
  });

  it("drops a horizon the API does not offer and keeps every other preference", () => {
    expect(withOfferedPredictionMinutes(prefs(45), offered)).toEqual({
      glucoseUnits: "mmol",
      prediction: { enabled: true, minutes: undefined, displayMode: "cone" },
    });
  });

  it("sends the preferences as they are when the offered list is not known", () => {
    const sent = prefs(45);

    expect(withOfferedPredictionMinutes(sent, undefined)).toBe(sent);
  });

  it("leaves preferences with no prediction preferences alone", () => {
    const sent: UserDisplayPreferences = { glucoseUnits: "mmol" };

    expect(withOfferedPredictionMinutes(sent, offered)).toBe(sent);
  });

  it("leaves preferences with no horizon alone", () => {
    const sent = prefs(undefined);

    expect(withOfferedPredictionMinutes(sent, offered)).toBe(sent);
  });
});
