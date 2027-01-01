import { satisfiesScope } from "./scopes.js";

/** Whether the API answers this viewer's read of the site's roles (`GET /api/v4/roles`). */
export function canListRoles(granted: readonly string[]): boolean {
  return ["roles.manage", "members.invite", "members.manage"].some((scope) =>
    satisfiesScope(granted, scope)
  );
}
