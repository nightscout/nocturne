import type { ConfirmQuestion } from "#lib/components/ui/confirm-dialog/index.js";
import { errorAffectedUserCount, errorCode, errorStatus } from "#lib/forms/submit-error.js";

const WOULD_LOCK_OUT_USERS = "would_lock_out_users";
const WOULD_LEAVE_RELAY_ONLY = "would_leave_relay_only";

/** What the change does to the provider. */
export type ProviderRemoval = "disable" | "delete";

function lockedOutText(removal: ProviderRemoval, count: number | undefined): string {
  const who =
    count === undefined
      ? "Some people can sign in only through it."
      : `People who can sign in only through it: ${count}.`;
  const then =
    removal === "disable"
      ? "They cannot sign in until you enable it again or an administrator gives them a recovery code."
      : "They cannot sign in until an administrator gives them a recovery code.";
  return `${who} ${then}`;
}

function relayOnlyText(count: number | undefined): string {
  const who =
    count === undefined
      ? "Some people will then sign in only through Nocturne Relay."
      : `People who will then sign in only through Nocturne Relay: ${count}.`;
  return `${who} When the relay stops, they cannot sign in until an administrator gives them a recovery code.`;
}

/**
 * Runs a provider change that the API refuses with 409 `would_lock_out_users` when some members
 * sign in only through that provider, or `would_leave_relay_only` when some would then sign in only
 * through Nocturne Relay, and on that refusal asks before running it again with the override.
 *
 * @returns Whether the change went through: false when the person declined the override.
 */
export async function withLockoutOverride(
  removal: ProviderRemoval,
  providerName: string | undefined,
  run: (force: boolean) => Promise<unknown>,
  ask: (question: ConfirmQuestion) => Promise<boolean>
): Promise<boolean> {
  try {
    await run(false);
    return true;
  } catch (err: unknown) {
    const code = errorStatus(err) === 409 ? errorCode(err) : undefined;
    if (code !== WOULD_LOCK_OUT_USERS && code !== WOULD_LEAVE_RELAY_ONLY) throw err;
    const count = errorAffectedUserCount(err);
    const proceed = await ask({
      title: removal === "disable" ? `Disable "${providerName}"?` : `Delete "${providerName}"?`,
      description:
        code === WOULD_LOCK_OUT_USERS ? lockedOutText(removal, count) : relayOnlyText(count),
      confirmLabel: removal === "disable" ? "Disable" : "Delete",
      destructive: true,
    });
    if (proceed) await run(true);
    return proceed;
  }
}
