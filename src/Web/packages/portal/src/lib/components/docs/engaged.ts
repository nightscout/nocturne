// A second counts only while the tab is visible and the reader has scrolled, moved the pointer,
// touched or typed within this window, so a page left open in the background or on an idle screen
// is not counted.
const IDLE_MS = 30_000;
export const TICK_MS = 1000;

const EVENTS = ["scroll", "pointermove", "pointerdown", "keydown", "touchstart"] as const;

export interface EngagedTimer {
  /** Counts as activity, such as the arrival on a page. */
  active(): void;
  stop(): void;
}

/** Calls `ontick` for each second that a person uses the page. */
export function watchEngaged(ontick: () => void): EngagedTimer {
  let lastActivity = Date.now();
  const active = () => {
    lastActivity = Date.now();
  };
  for (const name of EVENTS) window.addEventListener(name, active, { passive: true });
  const timer = setInterval(() => {
    if (document.visibilityState === "visible" && Date.now() - lastActivity <= IDLE_MS) ontick();
  }, TICK_MS);
  return {
    active,
    stop() {
      clearInterval(timer);
      for (const name of EVENTS) window.removeEventListener(name, active);
    },
  };
}
