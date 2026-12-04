/**
 * The spans that overlap the chart's x domain. A span wholly outside it would
 * only be drawn and then clipped away, which on a zoomed window is most of them.
 */
export function spansInDomain<T extends { displayStart: Date; displayEnd: Date }>(
  spans: readonly T[],
  domain: readonly (Date | number)[],
): T[] {
  const from = Number(domain[0]);
  const to = Number(domain[domain.length - 1]);
  return spans.filter(
    (span) => span.displayEnd.getTime() > from && span.displayStart.getTime() < to,
  );
}
