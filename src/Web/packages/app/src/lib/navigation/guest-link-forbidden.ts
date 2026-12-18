import { error } from "@sveltejs/kit";

/** The code of the refusal a live guest gets from a page its grant does not cover. */
export const GUEST_LINK_FORBIDDEN_CODE = "guest_link_forbidden";

/**
 * Refuses a live guest a page its grant does not cover. A guest has no account to sign into, so the
 * refusal never sends it to sign in.
 */
export function refuseGuestLink(): never {
  // @wc-ignore
  // A status phrase: the page shows `guestLinkForbiddenError`, chosen by the code.
  error(403, { message: "Guest link cannot open this page", code: GUEST_LINK_FORBIDDEN_CODE });
}
