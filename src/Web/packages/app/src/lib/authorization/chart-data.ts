import { CHART_SCOPES } from "@nocturne/api-client/scope-rules";
import { satisfiesScope } from "./scopes";

/**
 * Whether the dashboard chart has nothing to draw for the viewer, because the endpoint refuses
 * every scope they hold. An empty grant is one that could not be read, and refuses nothing.
 */
export function chartRefused(granted: readonly string[] | undefined): boolean {
  return !!granted?.length && !CHART_SCOPES.some((scope) => satisfiesScope(granted, scope));
}
