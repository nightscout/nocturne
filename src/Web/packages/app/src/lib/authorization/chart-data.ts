import { satisfiesScope } from "./scopes";

/** The scopes the dashboard chart endpoint admits, any one of which is enough. */
const CHART_SCOPES = [
  "glucose.read",
  "treatments.read",
  "devices.read",
  "therapy.read",
  "heartrate.read",
  "stepcount.read",
  "sleep.read",
  "food.read",
];

/**
 * Whether the dashboard chart has nothing to draw for the viewer, because the endpoint refuses
 * every scope they hold. An empty grant is one that could not be read, and refuses nothing.
 */
export function chartRefused(granted: readonly string[] | undefined): boolean {
  return !!granted?.length && !CHART_SCOPES.some((scope) => satisfiesScope(granted, scope));
}
