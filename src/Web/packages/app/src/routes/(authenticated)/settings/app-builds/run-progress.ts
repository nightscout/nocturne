import { AppBuildRunState } from "#lib/api/index.js";

/** Whether GitHub has not ended the run: it waits to start, or it runs. */
export function isInProgress(state: AppBuildRunState | undefined): boolean {
  return state === AppBuildRunState.Queued || state === AppBuildRunState.Running;
}

const WAITING_SLOWDOWN = 6;

/**
 * How long to wait between reads of runs in these states, or undefined when none is in progress. A
 * run can wait to start for days (for an approval, for another run, for a runner), so only a run
 * that runs is read every `pollMs`.
 */
export function pollIntervalMs(
  states: readonly (AppBuildRunState | undefined)[],
  pollMs: number
): number | undefined {
  if (states.includes(AppBuildRunState.Running)) return pollMs;
  if (states.includes(AppBuildRunState.Queued)) return pollMs * WAITING_SLOWDOWN;
  return undefined;
}
