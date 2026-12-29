import type { HealthSourceList } from "@nocturne/api-client";
import { getHeartRateSources } from "#lib/api/generated/heartRates.generated.remote.js";
import { getStepCountSources } from "#lib/api/generated/stepCounts.generated.remote.js";
import { getDataSourceDisplayName } from "#lib/utils/data-source-display.svelte.js";

/** A measurement with a source of its own, under its name in the data quality settings. */
export type HealthSourceMetric = "steps" | "heartRate";

export const healthSourceScopes: Record<HealthSourceMetric, string> = {
  steps: "stepcount.read",
  heartRate: "heartrate.read",
};

/** What saving any of the interface settings takes. */
export const healthSourceWriteScope = "alerts.readwrite";

export function healthSourceQuery(metric: HealthSourceMetric) {
  return metric === "steps" ? getStepCountSources() : getHeartRateSources();
}

export function healthMetricLabel(metric: HealthSourceMetric): string {
  return metric === "steps" ? "Steps" : "Heart rate";
}

/**
 * The connector that copies another Nocturne names the source it copied after its own name and a
 * slash.
 */
const copyPrefix = "nocturne-remote-connector/";

/** Whether a listed source holds records that the connector with this data source stored. */
export function isSourceOf(source: string | undefined, connector: string): boolean {
  return source === connector || source?.startsWith(`${connector}/`) === true;
}

export function healthSourceName(source: string | undefined): string {
  if (source?.toLowerCase().startsWith(copyPrefix))
    return `${healthSourceName(source.slice(copyPrefix.length))} (from the followed Nocturne)`;
  return getDataSourceDisplayName(source) ?? "Records with no source name";
}

/** The source that a day with records of every source shows. */
export function preferredSource(list: HealthSourceList | undefined) {
  return list?.sources?.find((source) => source.isPreferred);
}
