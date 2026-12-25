import { transformChartData, type TransformedChartData } from "@nocturne/charts/core";

/**
 * One read of the chart's window. `readAt` is when it was asked for, in ms by the web server's
 * clock, which stamps the page's data and the browser's own reads alike. It says which of two reads
 * is the later one whatever order they arrive in: the later one holds every change the earlier
 * has.
 */
export type ChartRead = TransformedChartData & { readAt: number };

export async function readChart(
  read: () => Promise<Parameters<typeof transformChartData>[0]>
): Promise<ChartRead> {
  const readAt = Date.now();
  return { ...transformChartData(await read()), readAt };
}
