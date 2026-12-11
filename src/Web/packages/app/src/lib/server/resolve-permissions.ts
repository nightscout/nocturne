import type { MyPermissionsResponse } from "#lib/api/index.js";
import { isApiOutage } from "#lib/server/api-outage.js";

/**
 * Puts the grant a session read returned on locals, where {@link readPermissions} and the page
 * guards read it.
 */
export function applyGrant(locals: App.Locals, grant: MyPermissionsResponse | undefined): void {
  if (!grant) return;
  locals.effectivePermissions = grant.scopes ?? [];
  locals.limitTo24Hours = grant.limitTo24Hours ?? false;
  locals.refusedAsDemoSubject = grant.refusedAsDemoSubject ?? false;
  locals.refusedStaffWritesAsDemoSubject = grant.refusedStaffWritesAsDemoSubject ?? false;
  locals.demoPersona = grant.demoPersona ?? null;
}

/**
 * The viewer's granted scopes and history window, which the UI uses to offer only what the viewer
 * can load. `authHandle` and `authenticateGuestSession` put a signed-in person's grant on locals
 * (`applyGrant`); a public share link never reaches them, so its grant (the share's shareable read
 * categories) is resolved here instead. Failure leaves the viewer with nothing rather than an
 * over-offer.
 */
export async function resolvePermissions(locals: App.Locals): Promise<MyPermissionsResponse> {
  try {
    return await readPermissions(locals);
  } catch {
    return {};
  }
}

/**
 * {@link resolvePermissions} for a caller that must tell an API outage from a verdict: an outage
 * rejects, and any other refusal from the API resolves to no grant.
 */
export async function readPermissions(locals: App.Locals): Promise<MyPermissionsResponse> {
  if (locals.effectivePermissions) {
    return {
      scopes: locals.effectivePermissions,
      limitTo24Hours: locals.limitTo24Hours ?? false,
      refusedAsDemoSubject: locals.refusedAsDemoSubject ?? false,
      refusedStaffWritesAsDemoSubject: locals.refusedStaffWritesAsDemoSubject ?? false,
      demoPersona: locals.demoPersona ?? undefined,
    };
  }
  if (!locals.isShareHost) return {};

  try {
    return await locals.apiClient.myPermissions.getMyPermissions();
  } catch (error) {
    if (isApiOutage(error)) throw error;
    return {};
  }
}
