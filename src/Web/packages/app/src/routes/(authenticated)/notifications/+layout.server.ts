import { SECTION_ACCESS } from "#lib/navigation/section-access.js";
import { requireSignedIn } from "#lib/server/request-sign-in.js";
import type { LayoutServerLoad } from "./$types";

export const load: LayoutServerLoad = async ({ locals }) => {
  requireSignedIn(locals, SECTION_ACCESS.notifications);
};
