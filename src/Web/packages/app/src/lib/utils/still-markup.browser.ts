/**
 * The browser's side of `#lib/server/still-markup.js`. Hydration claims whatever markup the server
 * left in an `{@html}` block, but only for a value that is not empty.
 */
export function stillMarkup(): string {
  return " ";
}
