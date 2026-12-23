import type { ReportResult } from "@nocturne/charts/core";
import { reportDay } from "#lib/reports/report-day.js";
import { endOfDay, startOfDay } from "#lib/utils/date-range.js";
import { formatMediumDateRange } from "#lib/utils/formatting.js";

/** The longest period the API answers for in one read (its limit on a date span). */
const LONGEST_MS = 366 * 86_400_000;

/**
 * The time a run's figures cover, as the API resolved it: one period where its panels' ranges meet,
 * else each separate one with its dates as its name.
 */
export function runPeriods(
  report: ReportResult | null
): { from: Date; to: Date; label?: string }[] {
  const windows = (report?.panels ?? [])
    .flatMap((panel) => {
      const layers = panel.tracks?.flatMap((track) => track.layers) ?? [];
      return layers.length > 0
        ? layers.map((layer) => layer.window)
        : (panel.periods ?? [panel.window]);
    })
    .sort((a, b) => a.from - b.from);
  const joined: { from: number; to: number }[] = [];
  for (const { from, to } of windows) {
    const last = joined.at(-1);
    if (last && from <= last.to && Math.max(last.to, to) - last.from <= LONGEST_MS)
      last.to = Math.max(last.to, to);
    else joined.push({ from, to });
  }
  return joined.map(({ from, to }) => ({
    from: new Date(from),
    to: new Date(to),
    label:
      joined.length === 1
        ? undefined
        : formatMediumDateRange(
            startOfDay(reportDay(new Date(from))),
            endOfDay(reportDay(new Date(to - 1)))
          ),
  }));
}
