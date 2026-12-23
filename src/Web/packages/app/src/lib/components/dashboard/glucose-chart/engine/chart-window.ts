export const FIVE_MINUTES_MS = 5 * 60 * 1000;

/** What the chart asks for to draw `from` to `to`: whole five-minute steps that cover it. */
export function chartWindow({ from, to }: { from: Date; to: Date }) {
  return {
    startTime: Math.floor(from.getTime() / FIVE_MINUTES_MS) * FIVE_MINUTES_MS,
    endTime: Math.ceil(to.getTime() / FIVE_MINUTES_MS) * FIVE_MINUTES_MS,
    intervalMinutes: 5,
  };
}
