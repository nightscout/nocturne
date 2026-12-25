import type { PasskeyCeremony } from "./passkey-errors.js";

export const cancelled = (): Record<PasskeyCeremony, string> => ({
  login:
    "No passkey was used. Try again, or sign in with a recovery code or your authenticator app.",
  register: "No passkey was created. Try again when your device prompts you.",
});

export const alreadyRegistered = () =>
  "This device already has a passkey for that account. Try signing in with it instead.";

export const cannotBeUsed = () =>
  "You cannot use this passkey here. Use a different sign-in method.";

export const closedEarly = () => "The passkey prompt closed before it finished. Try again.";

export const blocked = () =>
  "Your browser blocked the passkey prompt for this address. Make sure that the address is correct, and try again.";

export const unsupported = () =>
  "This device cannot create a passkey. Use an authenticator app or a recovery code instead.";

export const optionsFailed = () => "Could not start the passkey step. Wait a moment and try again.";

export const stepFailed = () => "Could not complete this step. Try again.";
