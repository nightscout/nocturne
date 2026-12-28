import type { DocumentPulse } from "#lib/utils/served-with-document.js";

/** The answers a document brings behind the page, each null where its read failed. */
export interface PageOpening {
  servedAt: number;
  /** By {@link openingKey}. */
  answers: Record<string, Promise<unknown>>;
  /** Beats until every answer is read. */
  pulse: DocumentPulse;
}

/**
 * What identifies a read on the server and in the page: the query's name and its argument, where a
 * field left out and one set to nothing are the same.
 */
export function openingKey(query: string, arg?: object | null): string {
  const given: Record<string, unknown> = { ...arg };
  const fields = Object.entries(given)
    .filter(([, value]) => value != null)
    .sort(([a], [b]) => (a < b ? -1 : 1));
  return `${query}:${JSON.stringify(fields)}`;
}
