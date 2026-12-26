import { SetupSignInFailure, SignInRefusal } from "@nocturne/api-client";

/** Holds why the API sent a provider sign-in back to setup without a session. */
export const SETUP_REFUSAL_PARAM = "reason";

/**
 * The sentence for the refusal in the address, or null when there is none. Anyone can write the
 * address, so a reason it does not know gets the general sentence and is never shown itself. The
 * API also names setup complete when another attempt holds the setup, so that is said only where
 * setup is `closed`: while it is open there is no account to sign in to.
 */
export function setupRefusalMessage(
  address: { searchParams: Pick<URLSearchParams, "get"> },
  { closed }: { closed: boolean }
): string | null {
  const reason = address.searchParams.get(SETUP_REFUSAL_PARAM);
  if (reason === null) return null;
  if (reason === SetupSignInFailure.SetupAlreadyComplete && closed) {
    return "Setup is already complete. Sign in instead.";
  }
  if (reason === SignInRefusal.NotAMember) return "This account is not a member.";
  return "Sign-in failed. Try again.";
}
