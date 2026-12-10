import { signInAddress } from "#lib/navigation/sign-in-address.js";
import { answerUnauthorizedQuery } from "#lib/server/unauthorized-query.js";

/**
 * The sign-in half of the locals `requestContextHandle` leaves on a request
 * made from `page`, for a test that stubs `getRequestEvent`. Spread it into the
 * stub's locals beside what the test needs.
 */
export function signedOutLocals(isShareHost: boolean, page: string) {
  const locals = {
    isShareHost,
    signInAddress: () => signInAddress(page),
    answerUnauthorizedQuery: (): never => answerUnauthorizedQuery(locals),
  };
  return locals;
}
