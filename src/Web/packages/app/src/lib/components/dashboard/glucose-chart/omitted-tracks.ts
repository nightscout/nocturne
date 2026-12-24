import type { LegendToggle } from "@nocturne/charts";

/** Each legend button and the categories it draws from; without all of them it has nothing to show. */
const DRAWN_FROM: readonly { track: LegendToggle; scopes: readonly string[] }[] = [
  { track: "basal", scopes: ["treatments.read"] },
  { track: "iob", scopes: ["treatments.read"] },
  { track: "cob", scopes: ["treatments.read"] },
  { track: "bolus", scopes: ["treatments.read"] },
  { track: "carbs", scopes: ["treatments.read"] },
  { track: "pumpModes", scopes: ["devices.read"] },
  { track: "overrideSpans", scopes: ["treatments.read"] },
  { track: "profileSpans", scopes: ["therapy.read"] },
  { track: "activitySpans", scopes: ["treatments.read", "sleep.read"] },
];

/** The legend buttons left with no data by the categories the server withheld. */
export function omittedTracks(withheld: readonly string[]): LegendToggle[] {
  return DRAWN_FROM.filter(({ scopes }) => scopes.every((s) => withheld.includes(s))).map(
    ({ track }) => track
  );
}
