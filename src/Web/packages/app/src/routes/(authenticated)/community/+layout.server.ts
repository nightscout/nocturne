import { SECTION_ACCESS } from "#lib/navigation/section-access.js";
import { requireSignedIn } from "#lib/server/request-sign-in.js";
import type { LayoutServerLoad } from "./$types";

/** Community requires a signed-in member, as the translation editor saves drafts to the account. */
export const load: LayoutServerLoad = async ({ locals }) => {
  requireSignedIn(locals, SECTION_ACCESS.community);
};
