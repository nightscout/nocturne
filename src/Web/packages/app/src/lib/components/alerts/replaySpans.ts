import { AlertReplayEventKind, type AlertReplayEvent } from "@nocturne/api-client";

/** The time an alert was active in a replay, in unix milliseconds. */
export interface AlertSpan {
  ruleId: string | undefined;
  severity: AlertReplayEvent["severity"];
  /** Whether the alert would have stayed silent. */
  silent: boolean;
  startMs: number;
  /** Where the bar stops: the end of the alert, or `untilMs` when that comes first. */
  endMs: number;
  /** Whether the alert was still active at `endMs`. */
  open: boolean;
}

export function isEnd(kind: AlertReplayEventKind | undefined): boolean {
  return kind === AlertReplayEventKind.Closed || kind === AlertReplayEventKind.AutoResolved;
}

export function isSilent(kind: AlertReplayEventKind | undefined): boolean {
  return kind === AlertReplayEventKind.SuppressedByDnd || kind === AlertReplayEventKind.Superseded;
}

/** The alerts that started by `untilMs`, each up to its end or to `untilMs`. */
export function alertSpans(events: AlertReplayEvent[], untilMs: number): AlertSpan[] {
  return events.flatMap((ev) => {
    const startMs = ev.at ? new Date(ev.at).getTime() : NaN;
    if (isEnd(ev.kind) || !(startMs <= untilMs)) return [];
    const endedMs = ev.endedAt ? new Date(ev.endedAt).getTime() : Infinity;
    return [
      {
        ruleId: ev.ruleId,
        severity: ev.severity,
        silent: isSilent(ev.kind),
        startMs,
        endMs: Math.min(endedMs, untilMs),
        open: endedMs > untilMs,
      },
    ];
  });
}
