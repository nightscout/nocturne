import { requireSignedIn } from "#lib/server/request-sign-in.js";
import type { LayoutServerLoad } from "./$types";

/**
 * Trackers always require a signed-in member: the share host renders the
 * authenticated shell for an anonymous visitor, and its pages write.
 */
export const load: LayoutServerLoad = async ({ locals }) => {
  requireSignedIn(locals);
};
