import { describe, it, expect, vi } from "vitest";
import {
  formatCountdown,
  formatElapsedDuration,
  formatElapsedMs,
  formatMinutesDuration,
} from "./duration.svelte";

describe("formatMinutesDuration", () => {
  it("renders zero and negatives as 0m", () => {
    expect(formatMinutesDuration(0)).toBe("0m");
    expect(formatMinutesDuration(-30)).toBe("0m");
  });

  it("renders a sub-hour span in minutes", () => {
    expect(formatMinutesDuration(45)).toBe("45m");
  });

  it("drops the minutes when the span is whole hours", () => {
    expect(formatMinutesDuration(180)).toBe("3h");
  });

  it("rounds to the nearest minute rather than truncating", () => {
    expect(formatMinutesDuration(89.6)).toBe("1h 30m");
  });

  it("carries a rounded 60th minute into the hour", () => {
    expect(formatMinutesDuration(119.7)).toBe("2h");
  });

  it("keeps counting in hours past a day", () => {
    expect(formatMinutesDuration(25 * 60 + 30)).toBe("25h 30m");
    expect(formatMinutesDuration(48 * 60)).toBe("48h");
  });
});

describe("formatCountdown", () => {
  const now = Date.parse("2025-03-05T14:00:00Z");
  const at = (offsetMs: number) => new Date(now + offsetMs);

  it("reads under a minute as 0m", () => {
    expect(formatCountdown(at(30_000), now)).toBe("0m");
  });

  it("floors to the whole minute instead of rounding", () => {
    expect(formatCountdown(at(59 * 60_000 + 59_900), now)).toBe("59m");
    expect(formatCountdown(at(60 * 60_000 - 1 + 3_600_000), now)).toBe("1h 59m");
  });

  it("is null for a time that is not a date", () => {
    expect(formatCountdown("not a date", now)).toBeNull();
  });

  it("drops the minutes when exactly whole hours are left", () => {
    expect(formatCountdown(at(2 * 3_600_000), now)).toBe("2h");
  });

  it("reads 1 h 59 m 59 s as 1h 59m", () => {
    expect(formatCountdown(at(3_600_000 + 59 * 60_000 + 59_000), now)).toBe(
      "1h 59m"
    );
  });

  it("yields null once the instant has passed or is now", () => {
    expect(formatCountdown(at(-1), now)).toBeNull();
    expect(formatCountdown(at(0), now)).toBeNull();
  });

  it("accepts a Date or an ISO string", () => {
    const iso = "2025-03-05T16:15:00Z";
    expect(formatCountdown(new Date(iso), now)).toBe("2h 15m");
    expect(formatCountdown(iso, now)).toBe("2h 15m");
  });
});

describe("formatElapsedDuration", () => {
  const start = new Date("2025-03-05T14:00:00Z");

  it("yields the caller's placeholder when there is no start", () => {
    expect(formatElapsedDuration(undefined, new Date())).toBe("");
    expect(formatElapsedDuration(null, new Date(), "-")).toBe("-");
  });

  it("yields the caller's placeholder for an unparseable start", () => {
    expect(formatElapsedDuration("not a date", new Date(), "-")).toBe("-");
  });

  it("renders anything under a minute as '< 1m'", () => {
    expect(formatElapsedDuration(start, new Date("2025-03-05T14:00:00Z"))).toBe(
      "< 1m"
    );
    expect(
      formatElapsedDuration(start, new Date("2025-03-05T14:00:59.900Z"))
    ).toBe("< 1m");
  });

  it("renders a sub-hour span in minutes", () => {
    expect(formatElapsedDuration(start, new Date("2025-03-05T14:45:00Z"))).toBe(
      "45m"
    );
  });

  it("renders a longer span in hours and minutes", () => {
    expect(formatElapsedDuration(start, new Date("2025-03-05T15:12:00Z"))).toBe(
      "1h 12m"
    );
  });

  it("accepts ISO strings on either side", () => {
    expect(
      formatElapsedDuration("2025-03-05T14:00:00Z", "2025-03-05T15:12:00Z")
    ).toBe("1h 12m");
  });

  it("measures a still-running span to now", () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2025-03-05T15:00:00Z"));
    try {
      expect(
        formatElapsedDuration(new Date("2025-03-05T14:30:00Z"), undefined)
      ).toBe("30m");
    } finally {
      vi.useRealTimers();
    }
  });

  it("clamps an end before the start", () => {
    expect(formatElapsedDuration(start, new Date("2025-03-05T13:00:00Z"))).toBe(
      "< 1m"
    );
  });
});

describe("formatElapsedMs", () => {
  it("yields the caller's placeholder when there is no measurement", () => {
    expect(formatElapsedMs(undefined)).toBe("N/A");
    expect(formatElapsedMs(null, "—")).toBe("—");
  });

  it("keeps milliseconds below a second", () => {
    expect(formatElapsedMs(0)).toBe("0ms");
    expect(formatElapsedMs(820)).toBe("820ms");
    expect(formatElapsedMs(999)).toBe("999ms");
  });

  it("switches to seconds at a second", () => {
    expect(formatElapsedMs(1000)).toBe("1.00s");
    expect(formatElapsedMs(1204)).toBe("1.20s");
  });
});
