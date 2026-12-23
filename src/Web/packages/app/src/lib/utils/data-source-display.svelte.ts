import { DataSourceKind, type ConnectionStream, type DataSourceLabel } from "@nocturne/api-client";
import { page } from "$app/state";

/** How a source with no brand name reads. Built per call so each label follows the active locale. */
function kindLabels(): Record<DataSourceKind, string> {
  return {
    [DataSourceKind.ManualEntry]: "Manual entry",
    [DataSourceKind.Careportal]: "Careportal",
    [DataSourceKind.ApiClient]: "API client",
    [DataSourceKind.MongoDbImport]: "MongoDB import",
    [DataSourceKind.NightscoutApiImport]: "Nightscout import",
    [DataSourceKind.CsvImport]: "CSV import",
    [DataSourceKind.TidepoolImport]: "Tidepool import",
    [DataSourceKind.System]: "System",
    [DataSourceKind.WebSocket]: "WebSocket",
    [DataSourceKind.Tracker]: "Tracker",
    [DataSourceKind.SensorSessionInference]: "Sensor session inference",
    [DataSourceKind.Demo]: "Demo",
    [DataSourceKind.Testing]: "Testing",
    [DataSourceKind.Unknown]: "Unknown",
  };
}

/** The label of a source with no brand name. */
export function dataSourceKindLabel(kind: DataSourceKind): string {
  return kindLabels()[kind];
}

/**
 * The name of a data source id: the served brand name, else the label of its served kind, else the
 * raw id in title case (a third-party uploader's own string). Null when there is no id. The id is
 * compared without case.
 */
export function dataSourceDisplayName(
  source: string | null | undefined,
  labels: readonly DataSourceLabel[] | undefined
): string | null {
  if (!source) return null;

  const lower = source.toLowerCase();
  const served = labels?.find((label) => label.id === lower);
  if (served?.brandName) return served.brandName;
  if (served?.kind) return dataSourceKindLabel(served.kind);

  return source.replace(/-/g, " ").replace(/\b\w/g, (c) => c.toUpperCase());
}

/**
 * The name of a data source id, from the catalogue the root layout load serves, so it holds on the
 * server render and the first client render. Read it in a `$derived` or a template, where the page
 * data is tracked.
 */
export function getDataSourceDisplayName(source: string | null | undefined): string | null {
  return dataSourceDisplayName(source, page.data.dataSourceLabels);
}

/**
 * The name of the app that uploaded a record and has a copy of its own, or null for a record that a
 * person, an import or Nocturne itself made: a source whose served kind is not an API client.
 */
export function uploadingAppName(source: string | null | undefined): string | null {
  const labels: readonly DataSourceLabel[] | undefined = page.data.dataSourceLabels;
  const id = source?.toLowerCase();
  const kind = labels?.find((label) => label.id === id)?.kind;
  if (kind && kind !== DataSourceKind.ApiClient) return null;
  return getDataSourceDisplayName(source);
}

/**
 * How a connection's stream reads: its device string, else the label of its kind, else its served
 * name or key.
 */
export function connectionStreamName(
  stream: Pick<ConnectionStream, "device" | "kind" | "name" | "key">
): string | undefined {
  return (
    stream.device ?? (stream.kind ? dataSourceKindLabel(stream.kind) : stream.name) ?? stream.key
  );
}
