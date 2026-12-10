import { resolveChartThresholds } from "@nocturne/charts/core";

/**
 * The realtime store's module with the tenant's chart thresholds carrying a
 * glucose ceiling, as the server sends one with the therapy state. For
 * `vi.mock("#lib/stores/realtime-store.svelte.js", ...)`.
 */
export function withGlucoseCeiling<T extends object>(
  original: T,
  glucoseYMax = 400
) {
  return {
    ...original,
    tenantChartThresholds: () => ({
      get current() {
        return resolveChartThresholds({ glucoseYMax });
      },
    }),
  };
}
