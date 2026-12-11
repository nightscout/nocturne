import { page } from "$app/state";

/**
 * Whether this session came from a sign-in link rather than a sign-in of the
 * person's own. The API refuses such a session the writes that make a
 * credential or a share, so a surface that offers one asks the person to sign
 * in first. Reactive where `page.data` is.
 */
export function isHandedOffSession(): boolean {
  return page.data.isHandedOffSession === true;
}
