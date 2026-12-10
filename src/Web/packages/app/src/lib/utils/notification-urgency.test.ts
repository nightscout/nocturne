import { describe, expect, it } from "vitest";
import { NotificationUrgency } from "#lib/api/index.js";
import {
  URGENCIES_BY_RANK,
  compareUrgency,
  urgencyRank,
} from "./notification-urgency.js";

describe("notification urgency order", () => {
  it("runs from Info through Warn and Hazard to Urgent", () => {
    const shuffled = [
      NotificationUrgency.Hazard,
      NotificationUrgency.Info,
      NotificationUrgency.Urgent,
      NotificationUrgency.Warn,
    ];
    expect(shuffled.sort(compareUrgency)).toEqual([
      NotificationUrgency.Info,
      NotificationUrgency.Warn,
      NotificationUrgency.Hazard,
      NotificationUrgency.Urgent,
    ]);
  });

  it("ranks every level in the enum, each apart", () => {
    const levels = Object.values(NotificationUrgency);
    const ranks = levels.map((level) => urgencyRank(level));
    expect(ranks.every((rank) => rank >= 0)).toBe(true);
    expect(new Set(ranks).size).toBe(levels.length);
    expect([...URGENCIES_BY_RANK].sort()).toEqual([...levels].sort());
  });

  it("lists the levels least urgent first", () => {
    expect(URGENCIES_BY_RANK).toEqual([
      NotificationUrgency.Info,
      NotificationUrgency.Warn,
      NotificationUrgency.Hazard,
      NotificationUrgency.Urgent,
    ]);
  });

  it("ranks no urgency below Info", () => {
    expect(urgencyRank(undefined)).toBeLessThan(
      urgencyRank(NotificationUrgency.Info)
    );
    expect(urgencyRank(null)).toBe(urgencyRank(undefined));
    expect(compareUrgency(undefined, NotificationUrgency.Info)).toBeLessThan(0);
  });

  it("compares equal levels as 0", () => {
    expect(
      compareUrgency(NotificationUrgency.Warn, NotificationUrgency.Warn)
    ).toBe(0);
  });
});
