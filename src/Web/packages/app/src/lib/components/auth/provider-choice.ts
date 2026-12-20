import type { OidcProviderInfo } from "@nocturne/api-client";

type Choice = Pick<OidcProviderInfo, "id" | "upstream">;

/**
 * A sign-in choice's key. One provider can be several choices: Nocturne Relay is one for each
 * upstream provider it offers, all with the relay's id.
 */
export function choiceKey(choice: Choice): string {
  return `${choice.id ?? ""}:${choice.upstream ?? ""}`;
}

/** The query that starts a sign-in or a link with this choice. */
export function choiceQuery(choice: Choice): Record<string, string> {
  return {
    provider: choice.id ?? "",
    ...(choice.upstream ? { upstream: choice.upstream } : {}),
  };
}
