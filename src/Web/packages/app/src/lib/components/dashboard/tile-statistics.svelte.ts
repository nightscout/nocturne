import { onMount } from "svelte";
import { page } from "$app/state";
import { getMultiPeriodStatistics } from "#lib/api/generated/statistics.generated.remote.js";
import { arrivesWithDocument, isNewDocument } from "#lib/utils/served-with-document.js";
import type { DashboardStatistics } from "./dashboard-statistics";

/** How old a document's statistics may be when a tile that shows them is mounted. */
const STATISTICS_MAX_AGE_MS = 5 * 60_000;

type Served = DashboardStatistics | Promise<DashboardStatistics | null> | null;

/**
 * What a statistics tile shows, for `{#await}`: the statistics the document came with, or still
 * brings behind the page, else the page's own read. Null until that read starts. Call while the
 * tile initialises.
 */
export function tileStatistics(): {
  readonly current: DashboardStatistics | PromiseLike<DashboardStatistics | null> | null;
} {
  const served: Served = page.data.statistics ?? null;
  let current = $state.raw<DashboardStatistics | PromiseLike<DashboardStatistics | null> | null>(
    served
  );
  onMount(() => {
    if (served === null || !isNewDocument(page.data.servedAt, STATISTICS_MAX_AGE_MS)) {
      current = getMultiPeriodStatistics();
    } else if (served instanceof Promise) {
      current = arrivesWithDocument(served, page.data.pulse).then(
        (statistics) => statistics ?? getMultiPeriodStatistics()
      );
    }
  });
  return {
    get current() {
      return current;
    },
  };
}
