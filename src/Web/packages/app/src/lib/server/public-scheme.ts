/**
 * The scheme of the instance's public addresses on BASE_DOMAIN, from BASE_SCHEME: `http` only when it
 * is set to that, else `https`, the scheme the API writes into the links it hands out. Read from
 * configuration rather than the request, so a page cached by its URL alone cannot be made to carry
 * addresses with another scheme by one request's `X-Forwarded-Proto`.
 */
export function publicScheme(): "http" | "https" {
  return process.env.BASE_SCHEME?.trim().toLowerCase() === "http" ? "http" : "https";
}
