/** Every character RFC 6265 leaves out of a cookie value, `;` among them. */
const NOT_IN_A_COOKIE_VALUE = /[^\x21\x23-\x2B\x2D-\x3A\x3C-\x5B\x5D-\x7E]/gu;

/**
 * A `Cookie` header from values the cookie jar has decoded, or null when there are none. What
 * cannot stand in a cookie value is percent-encoded, so a value stays one cookie whatever it holds;
 * the API decodes it again. A `%` is left as it is: a token some browsers hold was encoded twice,
 * and the API reads it only when the second encoding arrives as it was.
 */
export function cookieHeader(
  cookies: Iterable<readonly [name: string, value: string | undefined]>
): string | null {
  const pairs: string[] = [];
  for (const [name, value] of cookies) {
    if (value) pairs.push(`${name}=${value.replace(NOT_IN_A_COOKIE_VALUE, encodeURIComponent)}`);
  }
  return pairs.length > 0 ? pairs.join("; ") : null;
}
