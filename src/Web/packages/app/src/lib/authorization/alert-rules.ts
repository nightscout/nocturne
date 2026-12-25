import { satisfiesScope } from "./scopes";

/**
 * Whether the viewer may create, change, delete or test the tenant's alert rules. A rule belongs to
 * no single person, so one answer covers every rule. Unresolved scopes read as no.
 */
export function canChangeAlertRules(granted: readonly string[] | undefined): boolean {
  return satisfiesScope(granted ?? [], "alerts.readwrite");
}
