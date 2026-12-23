/** The limit of the script in app.html, which hides an older document's values. */
const NEW_DOCUMENT_MS = 60_000;

/** The longest a page waits for a value on its way behind the document before it reads its own. */
export const ARRIVAL_LIMIT_MS = 10_000;

/**
 * Whether the server rendered the document this recently, by this device's clock. Not the page's
 * own age: a restored tab loads an old document from the browser's cache.
 */
export function isNewDocument(
  servedAt: number | null | undefined,
  limitMs = NEW_DOCUMENT_MS
): boolean {
  return servedAt != null && Math.abs(Date.now() - servedAt) <= limitMs;
}

/**
 * A value the document brings behind the page, or null when it does not come. The promise SvelteKit
 * hands the page stays pending for good when the connection drops, so the wait has an end.
 */
export function arrivesWithDocument<T>(value: Promise<T>): Promise<T | null> {
  let limit: ReturnType<typeof setTimeout> | undefined;
  return Promise.race([
    value.catch(() => null),
    new Promise<null>((resolve) => {
      limit = setTimeout(resolve, ARRIVAL_LIMIT_MS, null);
    }),
  ]).finally(() => clearTimeout(limit));
}
