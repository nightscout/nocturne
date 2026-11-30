/** Whether this browser has the Screen Wake Lock API. */
export function canKeepScreenAwake(): boolean {
  return typeof navigator !== "undefined" && "wakeLock" in navigator;
}

/**
 * A screen wake lock, or null when the browser has no wake lock or refuses one (a hidden page, a
 * battery saver, a permissions policy).
 */
export async function requestScreenWakeLock(): Promise<WakeLockSentinel | null> {
  if (!canKeepScreenAwake()) return null;
  try {
    return await navigator.wakeLock.request("screen");
  } catch (err) {
    if (err instanceof DOMException) return null;
    throw err;
  }
}

/** A lock let go of sooner than this after it was granted counts toward {@link MAX_QUICK_RELEASES}. */
export const QUICK_RELEASE_MS = 10_000;

/**
 * How many locks in a row may be let go of quickly before the page stops asking until it is shown
 * again, so a browser that grants and at once lets go does not keep the page asking.
 */
export const MAX_QUICK_RELEASES = 5;

/** The wait before asking again after the first quick release; it doubles for each one after. */
export const RETRY_AFTER_MS = 1000;

/**
 * How often a page that is shown asks again for a lock the browser refused or kept letting go of,
 * as a screen left on for days may never be hidden.
 */
export const REFUSED_RETRY_MS = 5 * 60_000;

export type ScreenWakeLockStatus = "unsupported" | "waiting" | "held" | "refused";

/**
 * Keeps the screen on while the page is open. The browser lets go of a wake lock each time the page
 * is hidden, so it is asked for again each time the page is shown, and at once when the browser lets
 * go of it while the page is still shown (a battery saver that turns on).
 */
export class ScreenWakeLock {
  status = $state<ScreenWakeLockStatus>("waiting");
  private sentinel: WakeLockSentinel | null = null;
  private running = false;
  private requesting = false;
  private heldAt = 0;
  private quickReleases = 0;
  private retryTimer: ReturnType<typeof setTimeout> | null = null;

  start(): void {
    if (typeof document === "undefined") return;
    if (!canKeepScreenAwake()) {
      this.status = "unsupported";
      return;
    }
    this.running = true;
    document.addEventListener("visibilitychange", this.onVisibilityChange);
    void this.acquire();
  }

  stop(): void {
    this.running = false;
    this.cancelRetry();
    if (typeof document !== "undefined") {
      document.removeEventListener("visibilitychange", this.onVisibilityChange);
    }
    const sentinel = this.sentinel;
    this.sentinel = null;
    if (sentinel && !sentinel.released) void sentinel.release().catch(() => undefined);
  }

  private readonly onVisibilityChange = () => {
    if (document.visibilityState !== "visible") return;
    this.quickReleases = 0;
    this.cancelRetry();
    void this.acquire();
  };

  private readonly onRelease = () => {
    this.sentinel = null;
    if (!this.running) return;
    this.quickReleases = Date.now() - this.heldAt < QUICK_RELEASE_MS ? this.quickReleases + 1 : 0;
    if (this.quickReleases >= MAX_QUICK_RELEASES) {
      this.refuse();
      return;
    }
    this.status = "waiting";
    if (this.quickReleases === 0) {
      void this.acquire();
      return;
    }
    this.retryAfter(RETRY_AFTER_MS * 2 ** (this.quickReleases - 1));
  };

  private refuse(): void {
    this.status = "refused";
    this.retryAfter(REFUSED_RETRY_MS);
  }

  private retryAfter(delay: number): void {
    this.cancelRetry();
    this.retryTimer = setTimeout(() => {
      this.retryTimer = null;
      void this.acquire();
    }, delay);
  }

  private cancelRetry(): void {
    if (this.retryTimer) clearTimeout(this.retryTimer);
    this.retryTimer = null;
  }

  private async acquire(): Promise<void> {
    if (!this.running || this.sentinel || this.requesting) return;
    if (document.visibilityState !== "visible") return;
    this.requesting = true;
    let sentinel: WakeLockSentinel | null;
    try {
      sentinel = await requestScreenWakeLock();
    } finally {
      this.requesting = false;
    }
    if (!this.running) {
      void sentinel?.release().catch(() => undefined);
      return;
    }
    if (!sentinel) {
      this.refuse();
      return;
    }
    // Let go of while the request was answered, as when the page was hidden in between.
    if (sentinel.released) {
      this.status = "waiting";
      return;
    }
    this.sentinel = sentinel;
    this.heldAt = Date.now();
    sentinel.addEventListener("release", this.onRelease);
    this.status = "held";
  }
}
