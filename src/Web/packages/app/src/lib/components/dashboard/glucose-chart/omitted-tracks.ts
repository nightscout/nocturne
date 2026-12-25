import type { LegendToggle } from "@nocturne/charts";

interface TrackSource {
  track: LegendToggle;
  /** The categories it draws from; without all of them it has nothing to show. */
  scopes: readonly string[];
  /** The same on a shared link, which never serves a state span whatever categories it has. */
  shared?: readonly string[];
}

const DRAWN_FROM: readonly TrackSource[] = [
  { track: "basal", scopes: ["treatments.read"] },
  { track: "iob", scopes: ["treatments.read"] },
  { track: "cob", scopes: ["treatments.read"] },
  { track: "bolus", scopes: ["treatments.read"] },
  { track: "carbs", scopes: ["treatments.read"] },
  { track: "pumpModes", scopes: ["devices.read"], shared: [] },
  { track: "overrideSpans", scopes: ["treatments.read"], shared: [] },
  { track: "profileSpans", scopes: ["therapy.read"], shared: [] },
  { track: "activitySpans", scopes: ["treatments.read", "sleep.read"], shared: ["sleep.read"] },
];

/** The legend buttons left with no data by the categories the server withheld. */
export function omittedTracks(withheld: readonly string[], share: boolean): LegendToggle[] {
  return DRAWN_FROM.filter(({ scopes, shared }) =>
    ((share && shared) || scopes).every((s) => withheld.includes(s))
  ).map(({ track }) => track);
}
