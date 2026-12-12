import { redirect } from "@sveltejs/kit";
import type { LayoutServerLoad } from "./$types";
import { SHELL_DATA_KEY } from "#lib/constants/shell-data.js";

export const load: LayoutServerLoad = async ({ locals, depends }) => {
  depends(SHELL_DATA_KEY);
  if (!locals.isPlatformAdmin) {
    throw redirect(303, "/settings");
  }
};
