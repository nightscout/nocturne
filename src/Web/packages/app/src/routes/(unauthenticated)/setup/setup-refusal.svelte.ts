import { SetupSignInFailure, SignInRefusal } from "@nocturne/api-client";

/** Holds why the API sent a provider sign-in back to setup without a session. */
export const SETUP_REFUSAL_PARAM = "reason";

/**
 * The sentence for the refusal in the address, or null when there is none. Anyone can write the
 * address, so a reason it does not know gets the general sentence and is never shown itself.
 */
export function setupRefusalMessage(address: {
  searchParams: Pick<URLSearchParams, "get">;
}): string | null {
  const reason = address.searchParams.get(SETUP_REFUSAL_PARAM);
  switch (reason) {
    case null:
      return null;
    case SetupSignInFailure.SetupAlreadyComplete:
      return "Setup is already complete. Sign in instead.";
    case SignInRefusal.NotAMember:
      return "This account is not a member.";
    default:
      return "Sign-in failed. Try again.";
  }
}
