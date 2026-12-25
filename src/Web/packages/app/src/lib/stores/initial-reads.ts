/** The starting reads the document issued at parse time, keyed by request URL. */
export interface InitialReads {
  /** The clock, in epoch milliseconds, the prefetched URLs were built from. */
  now: number;
  responses: Map<string, Promise<Response>>;
}

declare global {
  interface Window {
    __nocturneInitialReads?: InitialReads;
    /** Set by the document on a share host, which may not read the current therapy state. */
    __nocturneShareHost?: boolean;
  }
}

/**
 * The age the prefetch is built for is the JS download wait; a wider bound only widens the gap
 * between the reads' `to` and the socket connecting.
 */
const MAX_AGE_MS = 15_000;
/** The span the store's starting reads cover, ending now. */
export const DAY_MS = 24 * 60 * 60 * 1000;
/**
 * How far after now a read ends: the API's `DeviceClockSkew`. A live event brings a record that is
 * this far ahead of the server's clock, so a read must be able to show that it changed or is gone.
 */
const CLOCK_SKEW_MS = 5 * 60_000;
/** The hours of glucose the store starts with: the sidebar sparkline draws from the store alone. */
export const GLUCOSE_WINDOW_HOURS = 3;

export function initialReadsStash(): InitialReads | undefined {
  return typeof window === "undefined" ? undefined : window.__nocturneInitialReads;
}

/** The clock the starting reads are built from: the prefetch's while it is fresh, so the URLs match. */
export function initialReadsClock(stash: InitialReads | undefined, nowMs: number): number {
  if (!stash) return nowMs;
  const age = nowMs - stash.now;
  return age >= 0 && age < MAX_AGE_MS ? stash.now : nowMs;
}

/** The ISO bounds of the starting reads. `initial-reads.prefetch.js` computes the same set. */
export function initialReadWindows(referenceMs: number): {
  oneDayAgo: string;
  to: string;
  glucoseFrom: string;
} {
  const oneDayAgoMs = referenceMs - DAY_MS;
  return {
    oneDayAgo: new Date(oneDayAgoMs).toISOString(),
    to: new Date(referenceMs + CLOCK_SKEW_MS).toISOString(),
    glucoseFrom: new Date(referenceMs - GLUCOSE_WINDOW_HOURS * 60 * 60 * 1000).toISOString(),
  };
}

/** Removes and returns the prefetched response for a GET of `url`, so it is consumed once. */
export function takeInitialRead(
  stash: InitialReads | undefined,
  url: RequestInfo,
  method: string | undefined
): Promise<Response> | undefined {
  if (!stash || typeof url !== "string") return undefined;
  if (method !== undefined && method.toUpperCase() !== "GET") return undefined;
  const response = stash.responses.get(url);
  if (response) stash.responses.delete(url);
  return response;
}

/** Cancels any prefetched response nothing took and drops the stash, so no body stays buffered. */
export function releaseInitialReads(): void {
  const stash = initialReadsStash();
  if (!stash) return;
  for (const response of stash.responses.values()) {
    response.then((r) => r.body?.cancel()).catch(() => {});
  }
  stash.responses.clear();
  delete window.__nocturneInitialReads;
}
