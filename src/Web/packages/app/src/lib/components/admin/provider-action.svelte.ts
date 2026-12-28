import { describeSubmitError } from "#lib/forms/submit-error.js";
import type { MessageState } from "#lib/hooks/message-state.svelte.js";

/** The sentences for the problem codes the provider admin endpoints answer with. */
export const providerErrorCodes = () => ({
  oidc_provider_config_managed: "Identity providers come from configuration. Change them there.",
  client_secret_required:
    "The issuer or the token endpoint changed. Enter the client secret again, then save.",
});

/**
 * Runs a provider action and puts what to show beside the provider list in `message`: an error for
 * a failure, a neutral message for a change the person declined, nothing when the change went
 * through.
 *
 * @param run Resolves false when the person declined to go on, as `withLockoutOverride` does.
 * @returns Whether the change went through.
 */
export async function runProviderAction(
  message: MessageState,
  run: () => Promise<boolean>,
  failure: string
): Promise<boolean> {
  try {
    if (await run()) {
      message.clear();
      return true;
    }
    message.neutral("Nocturne did not change the provider.");
  } catch (err: unknown) {
    message.error(describeSubmitError(err, failure, providerErrorCodes()));
  }
  return false;
}
