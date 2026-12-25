// The numbers `GlucoseCadence` and `GlucoseGaps` judge by on the server, which serves the result with
// a chart payload only. `GlucoseMirrorTests` fails when one differs.
const GAP_CADENCES = 3;
const LOCAL_CADENCE_RADIUS = 4;
const DEFAULT_CADENCE_MINUTES = 5;
const MAX_CADENCE_MINUTES = 15;
const MAX_CADENCE_EVIDENCE_MINUTES = MAX_CADENCE_MINUTES + 2;
const MIN_CADENCE_EVIDENCE_MINUTES = 0.75;

const MS_PER_MINUTE = 60_000;

function localCadenceMinutes(intervals: readonly number[], index: number): number {
  const around = intervals
    .slice(Math.max(0, index - LOCAL_CADENCE_RADIUS), index + LOCAL_CADENCE_RADIUS + 1)
    .filter((_, i) => i !== Math.min(index, LOCAL_CADENCE_RADIUS))
    .filter((m) => m >= MIN_CADENCE_EVIDENCE_MINUTES && m <= MAX_CADENCE_EVIDENCE_MINUTES)
    .sort((a, b) => a - b);
  if (around.length === 0) return DEFAULT_CADENCE_MINUTES;
  const middle = Math.floor(around.length / 2);
  const median =
    around.length % 2 === 0 ? (around[middle - 1] + around[middle]) / 2 : around[middle];
  return Math.min(median, MAX_CADENCE_MINUTES);
}

/**
 * For each of `times`, in milliseconds and oldest first, whether readings are missing before it: it
 * is further from the one before than three times the cadence of the readings around the two. The
 * rule of the server's `GlucoseGaps.Mark`, for readings that reach the page without its marks.
 */
export function followsHole(times: readonly number[]): boolean[] {
  const intervals = times.slice(1).map((time, i) => (time - times[i]) / MS_PER_MINUTE);
  return times.map(
    (_, i) => i > 0 && intervals[i - 1] > GAP_CADENCES * localCadenceMinutes(intervals, i - 1)
  );
}
