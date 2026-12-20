import type { OidcProviderInfo } from "@nocturne/api-client";

type Choice = Pick<OidcProviderInfo, "id" | "upstream">;

/**
 * A sign-in choice's key. One provider can be several choices: Nocturne Relay is one for each
 * upstream provider it offers, all with the relay's id.
 */
export function choiceKey(choice: Choice): string {
  return `${choice.id ?? ""}:${choice.upstream ?? ""}`;
}

function choiceQuery(choice: Choice): Record<string, string> {
  return {
    provider: choice.id ?? "",
    ...(choice.upstream ? { upstream: choice.upstream } : {}),
  };
}

/** The address that signs in with this choice, then returns to `returnUrl` when one is given. */
export function choiceSignInAddress(choice: Choice, returnUrl?: string): string {
  const params = new URLSearchParams({
    ...choiceQuery(choice),
    ...(returnUrl ? { returnUrl } : {}),
  });
  return `/api/auth/oidc/login?${params.toString()}`;
}

/** The address that links this choice to the signed-in account, then returns to `returnUrl`. */
export function choiceLinkAddress(choice: Choice, returnUrl: string): string {
  const params = new URLSearchParams({ ...choiceQuery(choice), returnUrl });
  return `/api/auth/oidc/link?${params.toString()}`;
}
