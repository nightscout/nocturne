type Metadata = Readonly<Record<string, unknown>> | null | undefined;

/** A notification's metadata value as text, or undefined when it is missing or empty. */
export function metadataText(metadata: Metadata, key: string): string | undefined {
  const value = metadata?.[key];
  if (value === null || value === undefined || typeof value === "object") return undefined;
  return String(value) || undefined;
}

/** A notification's metadata value as a finite number, or undefined when it holds none. */
export function metadataNumber(metadata: Metadata, key: string): number | undefined {
  const text = metadataText(metadata, key);
  const value = text === undefined ? Number.NaN : Number(text);
  return Number.isFinite(value) ? value : undefined;
}
