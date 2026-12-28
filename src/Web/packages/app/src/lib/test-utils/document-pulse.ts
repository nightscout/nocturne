import { vi } from "vitest";
import { ARRIVAL_LIMIT_MS, type DocumentPulse } from "#lib/utils/served-with-document.js";

/**
 * The pulse of a document whose server still reads. With `setTimeout` faked, `outlastLimit` beats
 * past the time a page waits in silence.
 */
export function openDocument() {
  let beat = () => {};
  const pulse = (): DocumentPulse => ({
    next: new Promise((resolve) => (beat = () => resolve(pulse()))),
  });
  return {
    pulse: pulse(),
    async outlastLimit() {
      for (let i = 0; i < 3; i++) {
        await vi.advanceTimersByTimeAsync(ARRIVAL_LIMIT_MS - 1);
        beat();
      }
      await vi.advanceTimersByTimeAsync(0);
    },
  };
}

/** The pulse of a document that was cut off before its first beat. */
export const silentPulse: DocumentPulse = { next: new Promise(() => {}) };
