import { describe, expect, it } from "vitest";
import {
  AlertReplayEventKind,
  AlertRuleSeverity,
  type AlertReplayEvent,
} from "@nocturne/api-client";
import { alertSpans } from "./replaySpans";

const at = (hour: number) => new Date(Date.UTC(2026, 3, 28, hour)).toISOString();
const ms = (hour: number) => Date.UTC(2026, 3, 28, hour);

const event = (kind: AlertReplayEventKind, hour: number, endedHour?: number): AlertReplayEvent => ({
  ruleId: "R1",
  severity: AlertRuleSeverity.Warning,
  kind,
  at: at(hour),
  endedAt: endedHour === undefined ? undefined : at(endedHour),
});

describe("alertSpans", () => {
  it.each([
    [AlertReplayEventKind.Fired, false],
    [AlertReplayEventKind.SuppressedByDnd, true],
    [AlertReplayEventKind.Superseded, true],
  ])("runs an alert from its start to its end: %s", (kind, silent) => {
    expect(alertSpans([event(kind, 2, 4)], ms(8))).toEqual([
      {
        ruleId: "R1",
        severity: AlertRuleSeverity.Warning,
        silent,
        startMs: ms(2),
        endMs: ms(4),
        open: false,
      },
    ]);
  });

  it("runs an alert with no end up to the time asked for, and says that it is open", () => {
    expect(alertSpans([event(AlertReplayEventKind.Fired, 2)], ms(8))).toMatchObject([
      { startMs: ms(2), endMs: ms(8), open: true },
    ]);
  });

  it("stops at the time asked for when the alert ends later, and is open there", () => {
    const events = [event(AlertReplayEventKind.Fired, 2, 6)];

    expect(alertSpans(events, ms(4))).toMatchObject([{ endMs: ms(4), open: true }]);
    expect(alertSpans(events, ms(6))).toMatchObject([{ endMs: ms(6), open: false }]);
  });

  it("leaves out an alert that starts after the time asked for", () => {
    const events = [event(AlertReplayEventKind.Fired, 2, 6)];

    expect(alertSpans(events, ms(1))).toEqual([]);
    expect(alertSpans(events, ms(2))).toHaveLength(1);
  });

  it("makes no span of an end", () => {
    const ends = [
      event(AlertReplayEventKind.Closed, 4),
      event(AlertReplayEventKind.AutoResolved, 5),
    ];

    expect(alertSpans(ends, ms(8))).toEqual([]);
  });
});
