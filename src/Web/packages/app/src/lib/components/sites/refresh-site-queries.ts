import type { SitePlacementKind } from "#lib/api/index.js";
import {
  getRunsWithoutSite,
  getSiteZones,
} from "#lib/api/generated/siteRotations.generated.remote.js";

/**
 * Reads the map and the trackers without a site again after a write of a site. Their queries are
 * not in the module of that write, so its own refresh does not reach them.
 */
export async function refreshSiteQueries(kind: SitePlacementKind): Promise<void> {
  await Promise.allSettled([getSiteZones({ kind }).refresh(), getRunsWithoutSite().refresh()]);
}
