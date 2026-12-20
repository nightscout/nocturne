import { AppBuildRunState, type AppBuildRun } from "#lib/api/index.js";

/** Whether GitHub has not ended the run: it waits to start, or it runs. */
export function isInProgress(state: AppBuildRunState | undefined): boolean {
  return state === AppBuildRunState.Queued || state === AppBuildRunState.Running;
}

/**
 * How long a run that waits to start is read as often as one that runs. A runner usually takes a
 * job in seconds. A run that waits longer than this waits for an approval, for another run or for a
 * runner, which can take days.
 */
export const NEW_RUN_MS = 5 * 60_000;

/** The slow rate, and the limit of the wait after reads that failed, in multiples of `pollMs`. */
export const SLOW_FACTOR = 6;
export const MAX_FACTOR = 30;

export interface PollInput {
  /** The answers that say what the run does: the run list's, the details', or both. */
  runs: readonly (Pick<AppBuildRun, "state" | "createdAt" | "updatedAt"> | undefined)[];
  /** A build was just started and its run is possibly not listed yet. */
  expecting?: boolean;
  pollMs: number;
  now: number;
  /** How many reads in a row failed. */
  failures: number;
}

const lastChange = (run: Pick<AppBuildRun, "createdAt" | "updatedAt">) =>
  Math.max(
    ...[run.updatedAt, run.createdAt].map((at) => (at ? Date.parse(at) : NaN)).filter(isFinite)
  );

/**
 * How long to wait before the next read, or undefined when there is nothing to watch. A run that
 * runs, a run that started to wait less than {@link NEW_RUN_MS} ago and an expected run are read
 * every `pollMs`. A run that waited longer is read every {@link SLOW_FACTOR} of that, and so is one
 * GitHub ended without saying how, because GitHub can say how later. Each read in a row that failed
 * doubles the wait, to {@link MAX_FACTOR} at most, because the last good answer then says nothing
 * about now.
 */
export function pollDelayMs({
  runs,
  expecting,
  pollMs,
  now,
  failures,
}: PollInput): number | undefined {
  const watched = runs.filter((run) => run !== undefined && isInProgress(run.state));
  const unsettled = runs.some((run) => run?.state === AppBuildRunState.Unknown);
  if (watched.length === 0 && !unsettled && !expecting) return undefined;

  const fast =
    expecting ||
    watched.some(
      (run) => run!.state === AppBuildRunState.Running || now - lastChange(run!) < NEW_RUN_MS
    );
  const base = fast ? pollMs : pollMs * SLOW_FACTOR;
  return Math.min(base * 2 ** failures, Math.max(base, pollMs * MAX_FACTOR));
}
