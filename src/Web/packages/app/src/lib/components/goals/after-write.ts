import { settled } from "svelte";

/** The longest the page waits for its own update after a goal write. */
const LONGEST_WAIT_MS = 2000;

/**
 * Waits until the page has taken in what a goal write changed. A write refreshes the goals before it returns, and that
 * can put another goal in the panel, whose trajectory then loads its report. A state change made while that update is
 * still loading overlaps it, which Svelte refuses in development ("Batch has scheduled effects"), and the page can lose
 * its controls. Call this after a goal command and before any state change that follows it.
 *
 * The wait has a limit: Svelte never settles an update that a later one made obsolete, and a control must not stay busy
 * for it.
 */
export function afterGoalWrite(): Promise<void> {
  return Promise.race([settled(), new Promise<void>((resolve) => setTimeout(resolve, LONGEST_WAIT_MS))]);
}
