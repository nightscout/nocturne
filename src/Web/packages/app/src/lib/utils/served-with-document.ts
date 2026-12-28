/** The limit of the script in app.html, which hides an older document's values. */
const NEW_DOCUMENT_MS = 60_000;

/**
 * The longest a page waits without a sign from the server before it reads a value itself that was
 * on its way behind the document.
 */
export const ARRIVAL_LIMIT_MS = 10_000;

/**
 * Signs of life that a document brings while the server still reads the values it streams, each one
 * bringing the next, and null once all are read. The browser does not tell a page that the
 * connection of its document was cut (Chromium leaves it `loading`), so without them a slow value
 * looks like a lost one.
 */
export interface DocumentPulse {
  next: Promise<DocumentPulse | null>;
}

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
 * hands the page stays pending for good when the connection drops, so the wait has an end:
 * {@link ARRIVAL_LIMIT_MS} after the last beat of `pulse`.
 */
export function arrivesWithDocument<T>(
  value: Promise<T>,
  pulse: DocumentPulse | null | undefined
): Promise<T | null> {
  return new Promise((resolve) => {
    let waiting = true;
    let limit: ReturnType<typeof setTimeout> | undefined;
    const end = (arrived: T | null) => {
      waiting = false;
      clearTimeout(limit);
      resolve(arrived);
    };
    const wait = () => {
      clearTimeout(limit);
      limit = setTimeout(end, ARRIVAL_LIMIT_MS, null);
    };
    const follow = async () => {
      let beat = pulse;
      while (beat) {
        beat = await beat.next;
        if (!waiting) return;
        wait();
      }
    };
    wait();
    value.then(end, () => end(null));
    void follow();
  });
}
