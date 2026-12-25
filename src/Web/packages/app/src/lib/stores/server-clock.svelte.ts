/**
 * How far the server's clock is ahead of this device's. It is taken from when an answer was asked
 * for, so it is never too small: a slow answer makes what it serves look older, and one read late
 * does not make it look new. Undefined before the first answer.
 */
let aheadMs = $state<number | undefined>();

/** `now` by this device's clock as the server's clock shows it. */
export function serverTime(now: number): number {
  return now + (aheadMs ?? 0);
}

/** Whether an answer has given the difference between the clocks. */
export function serverClockKnown(): boolean {
  return aheadMs !== undefined;
}

/**
 * Takes the difference between the clocks from an answer the server gave at `servedAt`, asked for
 * at `asked` or later. False when that time is not known and no earlier answer gave the
 * difference.
 */
export function readServerClock(servedAt: number, asked: number | undefined): boolean {
  // Each is the most the difference can be, unless a clock was set since it was taken.
  const least = servedAt - Date.now();
  const most = [aheadMs, asked === undefined ? undefined : servedAt - asked]
    .filter((ahead) => ahead !== undefined)
    .filter((ahead) => ahead >= least);
  if (most.length === 0) return false;

  aheadMs = Math.min(...most);
  return true;
}
