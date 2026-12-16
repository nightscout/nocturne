/**
 * How the artwork is presented on this device.
 *
 * `animated` plays each reveal and still honours the OS reduced-motion
 * setting, `still` draws the finished painting without simulating anything,
 * and `off` draws nothing at all.
 */
export type Presentation = 'animated' | 'still' | 'off';

export const PRESENTATIONS: readonly Presentation[] = ['animated', 'still', 'off'];

let current: Presentation = 'animated';
const listeners = new Set<(value: Presentation) => void>();

export function getPresentation(): Presentation {
  return current;
}

/**
 * Also written to `data-nwc-presentation` on `<html>`, which hides the
 * server-rendered stills under `off`. A host that knows the choice before its
 * scripts run (an inline script, a cookie read on the server) can write the
 * attribute itself, so a still it has turned off never shows.
 */
export function setPresentation(value: Presentation): void {
  if (value === current) return;
  current = value;
  if (typeof document !== 'undefined') document.documentElement.dataset.nwcPresentation = value;
  for (const listener of [...listeners]) listener(value);
}

/** Calls back on each change, not on subscribing. Returns the unsubscribe. */
export function subscribePresentation(listener: (value: Presentation) => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}
