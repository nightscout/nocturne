export function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/**
 * The value if it is a non-empty string, so `a || b` fallback chains over untyped payload fields
 * can be written as `nonEmptyString(a) ?? b`.
 */
export function nonEmptyString(value: unknown): string | undefined {
  return typeof value === "string" && value !== "" ? value : undefined;
}

/** Membership of a literal list, e.g. `Object.values(SomeEnum)`, as a guard. */
export function isOneOf<T extends string | number>(
  values: readonly T[],
  value: unknown
): value is T {
  return values.some((candidate) => candidate === value);
}

/** Membership of a generated string enum, as a guard. */
export function isStringEnumMember<E extends Record<string, string>>(
  enumObject: E,
  value: unknown
): value is E[keyof E] {
  return isOneOf(Object.values(enumObject), value);
}

/** The value when it is one of the list, else the fallback: a stored string read as a known option. */
export function oneOfOr<T extends string | number>(
  values: readonly T[],
  value: unknown,
  fallback: T
): T {
  return isOneOf(values, value) ? value : fallback;
}
