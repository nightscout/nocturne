import { signInAddress } from "#lib/navigation/sign-in-address.js";
import {
  answerUnauthorizedCommand,
  answerUnauthorizedQuery,
} from "#lib/server/unauthorized-query.js";

/**
 * The sign-in half of the locals `requestContextHandle` leaves on a request
 * made from `page`, for a test that stubs `getRequestEvent`. Spread it into the
 * stub's locals beside what the test needs.
 */
export function signInLocals(
  isShareHost: boolean,
  page: string,
  guestLinkExpired = false
) {
  const locals = {
    isShareHost,
    guestLinkExpired,
    signInAddress: () => signInAddress(page),
    answerUnauthorizedQuery: (): never => answerUnauthorizedQuery(locals),
    answerUnauthorizedCommand: (): never => answerUnauthorizedCommand(locals),
  };
  return locals;
}
