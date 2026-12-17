import { resolveChartThresholds } from "@nocturne/charts/core";

/**
 * The realtime store's `tenantChartThresholds`, answering the tenant's thresholds as the server
 * sends them with the therapy state: the defaults, or with a glucose ceiling when one is given.
 */
export function tenantThresholds(glucoseYMax?: number) {
  return () => ({
    get current() {
      return resolveChartThresholds(glucoseYMax === undefined ? {} : { glucoseYMax });
    },
  });
}

/**
 * The realtime store's module with the tenant's chart thresholds carrying a glucose ceiling, as the
 * server sends one with the therapy state. For `vi.mock("#lib/stores/realtime-store.svelte.js",
 * ...)`.
 */
export function withGlucoseCeiling<T extends object>(original: T, glucoseYMax = 400) {
  return { ...original, tenantChartThresholds: tenantThresholds(glucoseYMax) };
}
