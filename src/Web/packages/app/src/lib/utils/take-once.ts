const taken = new WeakSet<object>();

/**
 * `sent` the first time it is asked for, else null. Layout data outlives the page it was read for,
 * so a page that is opened again would otherwise show the answer of its first visit.
 */
export function takeOnce<T extends object>(sent: T | null | undefined): T | null {
  if (!sent || taken.has(sent)) return null;
  taken.add(sent);
  return sent;
}
