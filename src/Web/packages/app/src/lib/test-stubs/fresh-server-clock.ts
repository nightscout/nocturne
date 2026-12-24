/**
 * Stands in for `#lib/stores/server-clock.svelte.js`, whose state a page keeps for good, so that
 * each test can start with the clock of a page that just loaded:
 * `vi.mock("#lib/stores/server-clock.svelte.js", () =>
 * import("#lib/test-stubs/fresh-server-clock.js"))`.
 */
type ServerClock = typeof import("#lib/stores/server-clock.svelte.js");

let cases = 0;
let clock: ServerClock;

export async function freshServerClock(): Promise<void> {
  clock = await import(/* @vite-ignore */ `../stores/server-clock.svelte.ts?case=${++cases}`);
}

export const serverTime: ServerClock["serverTime"] = (now) => clock.serverTime(now);
export const serverClockKnown: ServerClock["serverClockKnown"] = () => clock.serverClockKnown();
export const readServerClock: ServerClock["readServerClock"] = (servedAt, asked) =>
  clock.readServerClock(servedAt, asked);
