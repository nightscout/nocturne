import { redirect } from "@sveltejs/kit";
import type { LayoutServerLoad } from "./$types";
import { setupStageFor } from "#lib/server/setup-hub.js";
import { SECTION_ACCESS } from "#lib/navigation/section-access.js";
import { requireSignedIn } from "#lib/server/request-sign-in.js";

/** A guided item belongs to the hub, so it has the hub's audience: an owner past the core. */
export const load: LayoutServerLoad = async ({ locals }) => {
  requireSignedIn(locals, SECTION_ACCESS.guidedSetup);
  const stage = await setupStageFor(locals);
  if (stage === "core") redirect(302, "/setup");
  if (stage === "not-owner") redirect(302, "/");
  return {};
};
