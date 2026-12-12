import { decodeBase64Utf8, encodeBase64Utf8 } from "#lib/utils/index.js";

/**
 * One row of a packing list as a link carries it. A catalogue item holds the ids `c` and `i`. A row
 * a person typed, or renamed, holds its own text in `l`. A link made before ids existed holds the
 * sender's category text in `c` and item text in `l`.
 */
export interface PackingEntry {
  c: string;
  i?: string;
  l?: string;
  q: number;
  p?: 1;
}

/** The category of a row a person added to a list. */
export const CUSTOM_CATEGORY = "custom";

/** What a link made before ids existed holds as the category of such a row. */
const LEGACY_CUSTOM_CATEGORY_TEXT = "Custom";

/** What the catalogue calls an id, or nothing for an id it does not know. */
export interface PackingNames {
  category(id: string): string | undefined;
  item(id: string): string | undefined;
}

export function encodePackingEntries(entries: readonly PackingEntry[]): string {
  return encodeBase64Utf8(JSON.stringify(entries));
}

function isEntry(value: unknown): value is PackingEntry {
  if (typeof value !== "object" || value === null) return false;
  if (!("c" in value) || !("q" in value)) return false;
  const i = "i" in value ? value.i : undefined;
  const l = "l" in value ? value.l : undefined;
  return (
    typeof value.c === "string" &&
    typeof value.q === "number" &&
    (i === undefined || typeof i === "string") &&
    (l === undefined || typeof l === "string") &&
    (typeof i === "string" || typeof l === "string")
  );
}

/** The rows of the link's `d` parameter, or none when it is absent or cannot be read. */
export function decodePackingEntries(param: string | null): PackingEntry[] {
  if (!param) return [];
  try {
    const decoded: unknown = JSON.parse(decodeBase64Utf8(decodeURIComponent(param)));
    if (!Array.isArray(decoded)) return [];
    return decoded.filter(isEntry).map((entry) => ({
      c: entry.c === LEGACY_CUSTOM_CATEGORY_TEXT ? CUSTOM_CATEGORY : entry.c,
      i: entry.i,
      l: entry.l,
      q: entry.q,
      p: entry.p ? 1 : undefined,
    }));
  } catch {
    return [];
  }
}

/** The text of a row's category: the catalogue's name for an id, else the text the link holds. */
export function packingCategoryText(entry: PackingEntry, names: PackingNames): string {
  return names.category(entry.c) ?? entry.c;
}

/**
 * The text of a row's item: the person's own text when the row has some, else the catalogue's name
 * for its id. A row whose id the catalogue no longer knows has none, and is not shown.
 */
export function packingItemText(entry: PackingEntry, names: PackingNames): string | undefined {
  if (entry.l !== undefined) return entry.l;
  return entry.i === undefined ? undefined : names.item(entry.i);
}

/** The rows that have text to show. */
export function readablePackingEntries(
  entries: readonly PackingEntry[],
  names: PackingNames
): PackingEntry[] {
  return entries.filter((entry) => packingItemText(entry, names) !== undefined);
}
