/**
 * A record as text to read: its own values, and the fields of the upload that have no place of
 * their own.
 */
export interface StoredValues {
  values: string;
  extra: string | null;
}

/** JSON that a field holds as text, such as the status of a loop, as the JSON it is. */
function opened(value: unknown): unknown {
  if (typeof value !== "string" || !/^\s*[[{]/.test(value)) return value;
  try {
    return JSON.parse(value);
  } catch {
    return value;
  }
}

export function storedValues(record: Record<string, unknown>): StoredValues {
  const { additionalProperties, ...values } = record;
  const held = Object.entries(values)
    .filter(([, value]) => value !== null && value !== undefined)
    .map(([key, value]) => [key, opened(value)]);
  const hasExtra =
    typeof additionalProperties === "object" &&
    additionalProperties !== null &&
    Object.keys(additionalProperties).length > 0;
  return {
    values: JSON.stringify(Object.fromEntries(held), null, 2),
    extra: hasExtra ? JSON.stringify(additionalProperties, null, 2) : null,
  };
}
