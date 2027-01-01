import { resolve } from "$app/paths";

/** The page of the last records a source sent, by the id of its connection or its `recordsKey`. */
export function latestRecordsHref(source: string): string {
  return `${resolve("settings/connectors/latest-records")}?source=${encodeURIComponent(source)}`;
}
