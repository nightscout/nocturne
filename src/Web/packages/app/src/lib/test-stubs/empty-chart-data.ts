import { transformChartData } from "@nocturne/charts/core";
import { remoteQuery } from "./remote-resource.js";

/** What `getChartData` answers for a test that draws a chart with nothing in it. */
export function emptyChartDataQuery() {
  const data = transformChartData({ maxBasalRate: 0, maxIob: 0, minIob: 0, maxCob: 0 });
  return remoteQuery(() => data);
}
