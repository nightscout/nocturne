import { resolveChartThresholds } from "@nocturne/charts/core";

/**
 * The realtime store's `tenantChartThresholds` before the server has sent the tenant's: the
 * defaults.
 */
export function tenantThresholds() {
  return () => ({
    get current() {
      return resolveChartThresholds({});
    },
  });
}
