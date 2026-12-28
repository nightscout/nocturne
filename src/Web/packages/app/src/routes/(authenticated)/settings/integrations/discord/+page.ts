import { redirect } from "@sveltejs/kit";
import type { PageLoad } from "./$types";

// Links of every chat platform are on one page.
export const load: PageLoad = async ({ url }) => {
  redirect(308, `/settings/integrations/chat${url.search}`);
};
