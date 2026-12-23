import { resolveChartThresholds } from "@nocturne/charts/core";

/**
 * The realtime store's `tenantChartThresholds` for a tenant the server has sent no cut-points for:
 * the defaults.
 */
export function tenantThresholds() {
  return () => ({
    get current() {
      return resolveChartThresholds({});
    },
  });
}
