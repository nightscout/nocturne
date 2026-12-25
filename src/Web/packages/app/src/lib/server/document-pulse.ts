import type { DocumentPulse } from "#lib/utils/served-with-document.js";

/** Well under the silence after which a page gives up (`ARRIVAL_LIMIT_MS`). */
export const BEAT_MS = 3_000;

/**
 * A {@link DocumentPulse} that beats until all `answers` have settled. Return it with the answers a
 * load streams: a stream in a stream, so each beat is a chunk of its own.
 */
export function pulseUntil(answers: readonly Promise<unknown>[]): DocumentPulse {
  const settled = Promise.allSettled(answers).then(() => true);
  const beat = async (): Promise<DocumentPulse | null> => {
    let timer: ReturnType<typeof setTimeout> | undefined;
    const ended = await Promise.race([
      settled,
      new Promise<false>((resolve) => {
        timer = setTimeout(resolve, BEAT_MS, false);
      }),
    ]);
    clearTimeout(timer);
    return ended ? null : { next: beat() };
  };
  return { next: beat() };
}
