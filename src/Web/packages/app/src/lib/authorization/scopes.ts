/**
 * Scope checks against the viewer's granted scopes (`page.data.effectivePermissions`, the API's
 * `GET /api/v4/me/permissions`).
 *
 * What a scope covers comes from the API's `Scope.CoveredBy`, which the build writes into the
 * client. A check here only decides what to offer: the endpoint still answers on the server's own
 * terms.
 */
import { SCOPE_COVERAGE } from "@nocturne/api-client/scope-rules";

const coverage = new Map(SCOPE_COVERAGE.map(({ scope, covers }) => [scope, covers]));

/** The other scopes that holding `scope` gives. */
export function coversOf(scope: string): readonly string[] {
  return coverage.get(scope) ?? [];
}

/** Whether `granted` covers `required`. */
export function satisfiesScope(granted: readonly string[], required: string): boolean {
  return granted.some((scope) => scope === required || coversOf(scope).includes(required));
}

/** Whether `granted` covers every scope in `required`. */
export function satisfiesAllScopes(
  granted: readonly string[],
  required: readonly string[]
): boolean {
  return required.every((scope) => satisfiesScope(granted, scope));
}
