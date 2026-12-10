import { describe, expect, it } from "vitest";
import { NotificationUrgency } from "#lib/api/index.js";
import { compareUrgency, urgencyRank } from "./notification-urgency.js";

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

  it("ranks every level apart", () => {
    const ranks = Object.values(NotificationUrgency).map((level) =>
      urgencyRank(level)
    );
    expect(new Set(ranks).size).toBe(Object.values(NotificationUrgency).length);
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
