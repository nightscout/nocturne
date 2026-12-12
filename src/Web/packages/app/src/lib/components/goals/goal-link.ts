import { resolve } from "$app/paths";

/** The query parameter that names the goal the Goals page opens on (`/goals?goal=<id>`). */
export const GOAL_PARAM = "goal";

/** A goal on this site: the Goals page, opened on the goal. */
export function goalHref(goalId: string): string {
  return `${resolve("/(authenticated)/goals")}?${GOAL_PARAM}=${encodeURIComponent(goalId)}`;
}

/**
 * A goal on another person's site, from that site's address (`personHref`): the site's Goals page,
 * opened on the goal.
 */
export function siteGoalHref(siteHref: string, goalId: string): string {
  const url = new URL("goals", siteHref);
  url.searchParams.set(GOAL_PARAM, goalId);
  return url.toString();
}
