/** How long one read may hold the document back. */
export const DOCUMENT_LIMIT_MS = 1500;

/** The promise's value, or null when it takes longer than {@link DOCUMENT_LIMIT_MS}. */
export function withinLimit<T>(promise: Promise<T>): Promise<T | null> {
  let limit: ReturnType<typeof setTimeout> | undefined;
  return Promise.race([
    promise,
    new Promise<null>((resolve) => {
      limit = setTimeout(resolve, DOCUMENT_LIMIT_MS, null);
    }),
  ]).finally(() => clearTimeout(limit));
}
