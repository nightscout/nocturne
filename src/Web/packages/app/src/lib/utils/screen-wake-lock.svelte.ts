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
    if (typeof document !== "undefined") {
      document.removeEventListener("visibilitychange", this.onVisibilityChange);
    }
    const sentinel = this.sentinel;
    this.sentinel = null;
    if (sentinel && !sentinel.released) void sentinel.release().catch(() => undefined);
  }

  private readonly onVisibilityChange = () => {
    if (document.visibilityState === "visible") void this.acquire();
  };

  private readonly onRelease = () => {
    this.sentinel = null;
    if (!this.running) return;
    this.status = "waiting";
    void this.acquire();
  };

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
      this.status = "refused";
      return;
    }
    // Let go of while the request was answered, as when the page was hidden in between.
    if (sentinel.released) {
      this.status = "waiting";
      return;
    }
    this.sentinel = sentinel;
    sentinel.addEventListener("release", this.onRelease);
    this.status = "held";
  }
}
