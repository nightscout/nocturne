import { SECTION_ACCESS } from "#lib/navigation/section-access.js";
import { requireSignedIn } from "#lib/server/request-sign-in.js";
import type { LayoutServerLoad } from "./$types";

/**
 * Settings always require authentication, even when the site is public. Without this guard,
 * unauthenticated visitors see a flash of the settings page before a client-side API failure
 * triggers the OAuth redirect.
 */
export const load: LayoutServerLoad = async ({ locals }) => {
  requireSignedIn(locals, SECTION_ACCESS.settings);
};
