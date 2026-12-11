import { resolve } from "$app/paths";

/** Where a recovery session enrols a new sign-in method for `username`. */
export function recoveryEnrolmentAddress(username: string): string {
  return `${resolve("/(unauthenticated)/auth/recovery/passkey")}?${new URLSearchParams({ username })}`;
}
