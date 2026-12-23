import { afterNextPaint } from "./after-next-paint";

/** Whether the document has gone live. Set by the root layout, whose mount is the last. */
export function isHydrated(): boolean {
  return typeof document !== "undefined" && document.documentElement.dataset.hydrated !== undefined;
}

const waiting = new Set<() => void>();
let running = false;

function runNext(): void {
  const [work] = waiting;
  running = work !== undefined;
  if (!work) return;
  afterNextPaint(() => {
    try {
      if (waiting.delete(work)) work();
    } finally {
      runNext();
    }
  });
}

/**
 * Runs `work` once the page answers input, each piece in a task of its own with a paint before it,
 * so a tap is never behind more than one. Call from `onMount`. Returns a cancel.
 */
export function afterHydration(work: () => void): () => void {
  waiting.add(work);
  if (!running) runNext();
  return () => waiting.delete(work);
}
