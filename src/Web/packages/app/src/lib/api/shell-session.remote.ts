import { query, getRequestEvent } from "$app/server";
import { error } from "@sveltejs/kit";
import { getStatus } from "#lib/api/generated/status.generated.remote.js";
import { errorStatus } from "#lib/forms/submit-error.js";
import { readPermissions } from "#lib/server/resolve-permissions.js";

/**
 * The session facts the authenticated shell was rendered from, read through the same request
 * handling its server load runs behind, without that load's onboarding and tenant redirects.
 *
 * Rejects with 503 when an API outage kept any of them from being read, so that a caller never
 * mistakes the outage for a sign-out or a withdrawn grant.
 *
 * `shareLinkLive` is false on a share host whose link no longer grants anonymous read, and true
 * elsewhere.
 */
export const getShellSession = query(async () => {
  const { locals } = getRequestEvent();
  if (locals.sessionUnreadable) error(503, "Session unavailable");

  try {
    const [permissions, shareLinkLive] = await Promise.all([
      readPermissions(locals),
      locals.isShareHost ? readShareLinkLive() : true,
    ]);

    return {
      subjectId: locals.isAuthenticated ? (locals.user?.subjectId ?? null) : null,
      scopes: permissions.scopes ?? [],
      limitTo24Hours: permissions.limitTo24Hours ?? false,
      isGuestSession: locals.isGuestSession ?? false,
      guestExpiresAt: locals.guestExpiresAt ?? null,
      shareLinkLive,
    };
  } catch {
    error(503, "Session unavailable");
  }
});

/** The statuses the generated arms name; any other 4xx is kept an outage, not a revoked link. */
const SHARE_STATUS_REFUSALS: ReadonlySet<number | undefined> = new Set([
  400, 401, 403, 404, 409, 429,
]);

async function readShareLinkLive(): Promise<boolean> {
  try {
    return (await getStatus()).anonymousReadAccess === true;
  } catch (e) {
    if (SHARE_STATUS_REFUSALS.has(errorStatus(e))) return false;
    throw e;
  }
}
