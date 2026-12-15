import { describeSubmitError } from "#lib/forms/submit-error.js";

/** What a provider action tells the person beside the list: a failure, or a change not made. */
export interface ProviderActionNotice {
  text: string;
  failed: boolean;
}

/** The sentences for the problem codes the provider admin endpoints answer with. */
export const providerErrorCodes = () => ({
  oidc_provider_config_managed: "Identity providers come from configuration. Change them there.",
});

/**
 * Runs a provider action and answers what to show beside the provider list, or null when the change
 * went through.
 *
 * @param run Resolves false when the person declined to go on, as `withLockoutOverride` does.
 */
export async function providerActionNotice(
  run: () => Promise<boolean>,
  failure: string
): Promise<ProviderActionNotice | null> {
  try {
    if (await run()) return null;
    return { text: "Nocturne did not change the provider.", failed: false };
  } catch (err: unknown) {
    return { text: describeSubmitError(err, failure, providerErrorCodes()), failed: true };
  }
}
