import { onMount } from "svelte";
import { page } from "$app/state";
import { getMultiPeriodStatistics } from "#lib/api/generated/statistics.generated.remote.js";
import type { DashboardStatistics } from "./dashboard-statistics";

/** How long the server reuses its statistics (StatisticsController), and so how old they may be. */
const STATISTICS_MAX_AGE_MS = 5 * 60_000;

type Served = DashboardStatistics | Promise<DashboardStatistics | null> | null;

function servedStatistics(): Served {
  // A tile can be added to the grid long after the document came.
  if (typeof window !== "undefined" && performance.now() > STATISTICS_MAX_AGE_MS) return null;
  const served: Served = page.data.statistics ?? null;
  return served;
}

/**
 * What a statistics tile shows, for `{#await}`: the statistics the document came with, or still
 * brings behind the page, else the page's own read. Null until that read starts. Call while the
 * tile initialises.
 */
export function tileStatistics(): {
  readonly current: DashboardStatistics | PromiseLike<DashboardStatistics | null> | null;
} {
  const served = servedStatistics();
  let current = $state.raw<DashboardStatistics | PromiseLike<DashboardStatistics | null> | null>(
    served
  );
  onMount(() => {
    if (served === null) current = getMultiPeriodStatistics();
    else if (served instanceof Promise) {
      current = served
        .catch(() => null)
        .then((statistics) => statistics ?? getMultiPeriodStatistics());
    }
  });
  return {
    get current() {
      return current;
    },
  };
}
