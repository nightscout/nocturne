import { SECTION_ACCESS } from "#lib/navigation/section-access.js";
import { requireSignedIn } from "#lib/server/request-sign-in.js";
import type { LayoutServerLoad } from "./$types";

/** The API refuses body sites to a share link and a guest link, so the page is a member's. */
export const load: LayoutServerLoad = async ({ locals }) => {
  requireSignedIn(locals, SECTION_ACCESS.bodySites);
};
