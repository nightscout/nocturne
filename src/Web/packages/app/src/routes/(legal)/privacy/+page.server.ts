import type { PageServerLoad } from "./$types";
import { getUsageTracking } from "#lib/api/generated/usageTrackings.generated.remote.js";

/**
 * Null when the server did not answer: the page is open to everybody and states the rest without
 * it.
 */
export const load: PageServerLoad = async () => {
  try {
    return { usageTrackingOn: (await getUsageTracking()).on ?? null };
  } catch {
    return { usageTrackingOn: null };
  }
};
