interface TimeSpan {
  startMills: number;
  endMills: number;
}

export interface StepPoint {
  t: number;
  /** A point the line or area is not drawn through, so what follows it starts a new stretch. */
  isBreak?: true;
}

/** A length sent in whole minutes can end a span this far short of the next start. */
const ROUNDED_END_MS = 60_000;

/** `spans`, oldest first, each held to the start of the next where a minute or less separates them. */
export function closeRoundedEnds<S extends TimeSpan>(spans: S[]): S[] {
  return spans.map((span, i) => {
    const gap = (spans[i + 1]?.startMills ?? 0) - span.endMills;
    return gap > 0 && gap <= ROUNDED_END_MS ? { ...span, endMills: span.endMills + gap } : span;
  });
}

/**
 * The points of a step line or area over `spans`, oldest first: each span holds its value to its
 * own end, and a break follows where the next one starts later.
 */
export function stepRuns<S extends TimeSpan, V extends object>(
  spans: S[],
  valueOf: (span: S) => V
): (V & StepPoint)[] {
  return spans.flatMap((span, i): (V & StepPoint)[] => {
    const value = valueOf(span);
    const start = { ...value, t: span.startMills };
    const next = spans[i + 1];
    if (next && next.startMills <= span.endMills) return [start];
    const end = { ...value, t: span.endMills };
    return next ? [start, end, { ...end, isBreak: true }] : [start, end];
  });
}
