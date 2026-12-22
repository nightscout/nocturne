import type { Entry } from "#lib/websocket/types.js";
import type { TransformedChartData } from "@nocturne/charts/core";
import { getGlucoseColor, markGlucoseRuns, type GlucoseThresholds } from "@nocturne/charts/core";
import type { GlucosePoint } from "@nocturne/charts";

/**
 * The server's glucose series with the realtime readings in [fromMs, toMs] it lacks, by time. Added
 * readings are coloured by `thresholds`, else the server payload's; with neither the series is
 * empty. Null `thresholds` are not known, which colours them neutral. `thresholds` with no
 * `chartData` draws the realtime readings alone. A reading further than the payload's gap limit
 * from the one before it starts a run, as the server's own marks do.
 */
export function mergeRealtimeGlucose(
  chartData: TransformedChartData | null,
  entries: readonly Entry[],
  fromMs: number,
  toMs: number,
  thresholds?: GlucoseThresholds | null
): GlucosePoint[] {
  const base = chartData?.glucoseData ?? [];
  const colourBy = thresholds === undefined ? chartData?.thresholds : thresholds;
  if (colourBy === undefined) return base;

  const byMills = new Map<number, GlucosePoint>();
  for (const p of base) byMills.set(p.time.getTime(), p);

  for (const e of entries) {
    if (
      e.type !== "sgv" ||
      e.mills == null ||
      e.sgv == null ||
      e.mills < fromMs ||
      e.mills > toMs ||
      byMills.has(e.mills)
    ) {
      continue;
    }
    byMills.set(e.mills, {
      time: new Date(e.mills),
      sgv: e.sgv,
      direction: e.direction,
      dataSource: e.data_source,
      color: getGlucoseColor(e.sgv, colourBy),
    });
  }

  const merged = [...byMills.values()].sort((a, b) => a.time.getTime() - b.time.getTime());
  return markGlucoseRuns(merged, chartData?.glucoseGapLimitMinutes ?? 0);
}
