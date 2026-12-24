import type { ConfirmQuestion } from "#lib/components/ui/confirm-dialog/index.js";
import { errorCode, errorStatus } from "#lib/forms/submit-error.js";

const WOULD_LOCK_OUT_USERS = "would_lock_out_users";
const WOULD_LEAVE_RELAY_ONLY = "would_leave_relay_only";

/**
 * Runs a provider change that the API refuses with 409 `would_lock_out_users` when some members
 * sign in only through that provider, or `would_leave_relay_only` when some would then sign in only
 * through Nocturne Relay, and on that refusal asks before running it again with the override.
 *
 * @returns Whether the change went through: false when the person declined the override.
 */
export async function withLockoutOverride(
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
    const proceed = await ask({
      title: "Continue anyway?",
      description:
        code === WOULD_LOCK_OUT_USERS
          ? `Some members sign in only through "${providerName}". They will be locked out until an administrator gives them a recovery code.`
          : "Some members will then sign in only through Nocturne Relay. When the relay stops, they cannot sign in until an administrator gives them a recovery code.",
      confirmLabel: "Continue",
      destructive: true,
    });
    if (proceed) await run(true);
    return proceed;
  }
}
