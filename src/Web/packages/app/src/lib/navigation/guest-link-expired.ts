import { error } from "@sveltejs/kit";

/**
 * The code of the refusal a browser whose guest link has ended gets in place of
 * sign-in.
 */
export const GUEST_LINK_EXPIRED_CODE = "guest_link_expired";

/**
 * Refuses a request from a browser whose guest link has ended. A guest has no
 * account to sign into, so every path that would send a signed-out visitor to
 * sign in answers a guest with this. The page words it from the code
 * (`describeRemoteError`).
 */
export function refuseExpiredGuestLink(): never {
  // @wc-ignore
  // A status phrase: the page shows `guestLinkExpiredError`, chosen by the code.
  error(401, { message: "Guest link expired", code: GUEST_LINK_EXPIRED_CODE });
}
