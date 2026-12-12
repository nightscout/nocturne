const ignore = () => {};

/**
 * Wraps `task` so one run is in flight at a time. A call when idle runs at once. Calls while a run
 * is in flight share one more run that starts when it ends, however many they are. Each call's
 * promise settles with the run that covers it, and a failed run does not stop later calls.
 */
export function singleFlightWithRerun(task: () => Promise<void>): () => Promise<void> {
  let inFlight: Promise<void> | null = null;
  let next: Promise<void> | null = null;

  const launch = (): Promise<void> => {
    const run = (async () => task())();
    inFlight = run;
    const finish = () => {
      if (inFlight === run && !next) inFlight = null;
    };
    run.then(finish, finish);
    return run;
  };

  return () => {
    if (!inFlight) return launch();
    next ??= inFlight.then(ignore, ignore).then(() => {
      next = null;
      return launch();
    });
    return next;
  };
}
