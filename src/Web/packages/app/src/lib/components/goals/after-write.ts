import { settled } from "svelte";

/**
 * Waits until the page has taken in what a goal write changed. A write refreshes the goals before it returns, and that
 * can put another goal in the panel, whose trajectory then loads its report. A state change made while that update is
 * still loading overlaps it, which Svelte refuses in development ("Batch has scheduled effects") and the page can lose
 * its controls. Call this after a goal command and before any state change that follows it.
 */
export function afterGoalWrite(): Promise<void> {
  return settled();
}
