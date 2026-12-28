/**
 * Runs `callback` in a task after the next frame, so state set before the call can paint first. A
 * hidden document gets no frames, so one that is hidden, or becomes hidden while it waits, runs it
 * in the next task instead. Returns a cancel.
 */
export function afterNextPaint(callback: () => void): () => void {
  let timeout: ReturnType<typeof setTimeout> | undefined;
  if (
    typeof requestAnimationFrame === "undefined" ||
    typeof document === "undefined" ||
    document.visibilityState === "hidden"
  ) {
    timeout = setTimeout(callback, 0);
    return () => clearTimeout(timeout);
  }
  const stopWaiting = () => {
    cancelAnimationFrame(frame);
    document.removeEventListener("visibilitychange", onHidden);
  };
  const runNext = () => {
    stopWaiting();
    timeout = setTimeout(callback, 0);
  };
  const onHidden = () => {
    if (document.visibilityState === "hidden") runNext();
  };
  const frame = requestAnimationFrame(runNext);
  document.addEventListener("visibilitychange", onHidden);
  return () => {
    stopWaiting();
    clearTimeout(timeout);
  };
}
