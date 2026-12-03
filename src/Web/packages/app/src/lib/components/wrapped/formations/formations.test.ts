import { describe, expect, it } from "vitest";
import type { WrappedDay } from "@nocturne/api-client";
import type { BuildContext, FieldDot, Target } from "../engine/dot-field.svelte.js";
import {
  bolusTiming,
  calendar,
  dayClock,
  daysInYear,
  histogram,
  HISTOGRAM,
  litStars,
  monthStarts,
  monthSwarm,
  paintOf,
  perDot,
  recoveries,
  sensors,
  trace,
  waffle100,
  waffles,
  weekdayOfIso,
  weekdaySwarm,
  yearRing,
} from "./formations.js";
import { busyNight, hourColumns, tower, typicalDay, walkTrail, zoneYear } from "./more-formations.js";
import { CARBS, amountHistogram, clockMatches, heartbeats, teacup } from "./odd-formations.js";
import { dateMatch, fineHistogram, fiveInARow, noonMidnight, sharedWork } from "./trivia-formations.js";

const MGDL_PER_MMOL = 18.0182;
const RANGE = { low: 70, high: 180 };

/** Four dots a day for `days` days, glucose cycling through the bands. */
function makeDots(days: number): FieldDot[] {
  const values = [60, 110, 150, 200];
  return Array.from({ length: days * 4 }, (_, i) => ({
    day: Math.floor(i / 4),
    minute: (i % 4) * 360 + 30,
    mgdl: values[i % 4]!,
  }));
}

/** One window day per date from 1 January 2026, a Thursday. */
function makeDays(count: number, tir: (i: number) => number | undefined = () => 80): WrappedDay[] {
  return Array.from({ length: count }, (_, i) => {
    const date = new Date(Date.UTC(2026, 0, 1 + i)).toISOString().slice(0, 10);
    const tirPercent = tir(i);
    return { day: i, date, tirPercent, full: tirPercent === 100, coverage: 1 };
  });
}

function ctx(dots: FieldDot[], days = 365): BuildContext {
  return { w: 300, h: 200, dots, days, range: RANGE, skyAt: (i) => ({ x: i, y: i }) };
}

const placed = (targets: (Target | null)[]) => targets.filter((t): t is Target => t !== null);
const lit = (targets: (Target | null)[]) => placed(targets).filter((t) => t.c === "accent");

const mmolShown = (mgdl: number) => Math.round((mgdl / MGDL_PER_MMOL) * 10) / 10;
const mgdlShown = (mgdl: number) => Math.round(mgdl);

describe("paintOf", () => {
  it("bands a reading against the person's range", () => {
    expect(paintOf(50, RANGE)).toBe("vlow");
    expect(paintOf(65, RANGE)).toBe("low");
    expect(paintOf(70, RANGE)).toBe("range");
    expect(paintOf(180, RANGE)).toBe("range");
    expect(paintOf(200, RANGE)).toBe("high");
    expect(paintOf(260, RANGE)).toBe("vhigh");
    expect(paintOf(75, { low: 80, high: 160 })).toBe("low");
  });
});

describe("helpers", () => {
  it("picks the smallest round step that fits the dots", () => {
    expect(perDot(400, 1000)).toBe(1);
    expect(perDot(4380 + 3104, 1300)).toBe(10);
    expect(perDot(98_416, 1300)).toBe(100);
  });

  it("reads weekdays and the year's shape from ISO dates", () => {
    expect(weekdayOfIso("2026-01-01")).toBe(3);
    expect(weekdayOfIso("2026-01-05")).toBe(0);
    expect(daysInYear(2026)).toBe(365);
    expect(daysInYear(2028)).toBe(366);
    expect(monthStarts(2026).slice(0, 3)).toEqual([0, 31, 59]);
  });
});

describe("dot formations", () => {
  it("places every dot on the year ring", () => {
    const dots = makeDots(10);
    expect(placed(yearRing(365)(ctx(dots)))).toHaveLength(dots.length);
  });

  it("lights only the golden hour on the day clock", () => {
    const dots = makeDots(10);
    const targets = dayClock(0)(ctx(dots));
    expect(placed(targets)).toHaveLength(dots.length);
    expect(placed(targets).filter((t) => t.c === "gold")).toHaveLength(10);
  });

  it("fills one disc per sensor", () => {
    const dots = makeDots(30);
    expect(placed(sensors(4)(ctx(dots)))).toHaveLength(120);
    expect(placed(sensors(0)(ctx(dots)))).toHaveLength(0);
  });

  it("stacks waffle columns up to their counts", () => {
    const dots = makeDots(30);
    const targets = waffles([
      { n: 15, c: "insulin" },
      { n: 7, c: "carbs" },
    ])(ctx(dots));
    expect(placed(targets).filter((t) => t.c === "insulin")).toHaveLength(15);
    expect(placed(targets).filter((t) => t.c === "carbs")).toHaveLength(7);
  });

  it("sends a trace's gaps back to the sky", () => {
    const values = [100, undefined, 120, null, 140];
    const targets = trace(values, 36, 252)(ctx(makeDots(10)));
    expect(placed(targets)).toHaveLength(3);
    expect(targets[1]).toBeNull();
  });

  it("thins a trace longer than the field", () => {
    const values = Array.from({ length: 864 }, () => 120);
    const targets = trace(values, 36, 252)(ctx(makeDots(100)));
    expect(placed(targets)).toHaveLength(288);
  });

  it("lights the full days the API marked, one dot per day", () => {
    const days = makeDays(60, (i) => (i % 10 === 0 ? 100 : 70));
    const targets = calendar(days)(ctx(makeDots(30), days.length));
    expect(placed(targets)).toHaveLength(60);
    expect(lit(targets)).toHaveLength(6);
  });

  it("leaves days with no time in range out of the swarms", () => {
    const days = makeDays(90, (i) => (i % 3 === 0 ? undefined : 75));
    const month = monthSwarm(days, 2)(ctx(makeDots(30), days.length));
    expect(placed(month)).toHaveLength(60);
    expect(lit(month).length).toBeGreaterThan(0);
    const week = weekdaySwarm(days, 4)(ctx(makeDots(30), days.length));
    expect(lit(week).length).toBeGreaterThan(0);
    expect(lit(week).length).toBeLessThan(placed(week).length);
  });

  it("lights the histogram column of the favourite value in each unit", () => {
    const dots = makeDots(10);
    const mmol = histogram(HISTOGRAM.mmol, mmolShown, 6.1)(ctx(dots));
    expect(placed(mmol)).toHaveLength(dots.length);
    expect(lit(mmol)).toHaveLength(10);
    const mgdl = histogram(HISTOGRAM.mgdl, mgdlShown, 150)(ctx(dots));
    expect(lit(mgdl)).toHaveLength(10);
  });

  it("places one dot per pre-bolused meal", () => {
    expect(placed(bolusTiming([5, 10, 15, 90])(ctx(makeDots(10))))).toHaveLength(4);
  });

  it("lights one star per compression low", () => {
    expect(placed(litStars(12)(ctx(makeDots(100))))).toHaveLength(12);
    expect(placed(litStars(0)(ctx(makeDots(10))))).toHaveLength(0);
  });

  it("fills the waffle to the percent", () => {
    const targets = waffle100(58, "range")(ctx(makeDots(30)));
    expect(placed(targets)).toHaveLength(100);
    expect(placed(targets).filter((t) => t.c === "range")).toHaveLength(58);
  });

  it("places one dot per recovery", () => {
    expect(placed(recoveries([12, 18, 25, 200])(ctx(makeDots(10))))).toHaveLength(4);
  });
});

describe("more formations", () => {
  it("draws the typical day through the faint year", () => {
    const values = Array.from({ length: 288 }, (_, i) => (i === 5 ? undefined : 110));
    const targets = typicalDay(values)(ctx(makeDots(365)));
    expect(lit(targets)).toHaveLength(287);
  });

  it("picks out the calmest hour", () => {
    const targets = hourColumns(0)(ctx(makeDots(10)));
    expect(lit(targets)).toHaveLength(10);
  });

  it("draws the night and one dot per loop change", () => {
    const values = Array.from({ length: 108 }, () => 120);
    const changes = Array.from({ length: 40 }, (_, i) => ({ minute: i * 10, up: i % 2 === 0 }));
    const targets = busyNight(values, changes)(ctx(makeDots(100)));
    expect(placed(targets)).toHaveLength(148);
    expect(placed(targets).filter((t) => t.c === "basal")).toHaveLength(40);
  });

  it("stacks every dot into the tower", () => {
    const dots = makeDots(20);
    expect(placed(tower(105, 120)(ctx(dots)))).toHaveLength(dots.length);
  });

  it("places one dot per day along the walk", () => {
    const daily = [8000, undefined, 12000, 3000];
    expect(placed(walkTrail(daily)(ctx(makeDots(10))))).toHaveLength(4);
    expect(placed(walkTrail([])(ctx(makeDots(10))))).toHaveLength(0);
  });

  it("puts each day's readings in the zone of that day", () => {
    const dots = makeDots(10);
    const trips = [{ zone: "Asia/Tokyo", fromDay: 2, toDay: 3 }];
    const targets = zoneYear(["Australia/Perth", "Asia/Tokyo", "Australia/Sydney"], "Australia/Sydney", trips)(
      ctx(dots, 10),
    );
    expect(placed(targets)).toHaveLength(dots.length);
    expect(placed(targets).filter((t) => t.r > 1.5)).toHaveLength(8);
  });
});

describe("odd formations", () => {
  it("lights one dot per clock match, in mmol/L and in mg/dL", () => {
    const dots = makeDots(100);
    const mmol = clockMatches(
      [
        { day: 1, minute: 750, value: 12.3 },
        { day: 2, minute: 300, value: 5 },
      ],
      (v) => v * MGDL_PER_MMOL,
    )(ctx(dots));
    expect(lit(mmol)).toHaveLength(2);
    const mgdl = clockMatches([{ day: 1, minute: 83, value: 123 }], (v) => v)(ctx(dots));
    expect(lit(mgdl)).toHaveLength(1);
  });

  it("groups amounts into dots and lights the favourite column", () => {
    const amounts = [30, 30, 30, 30, 45, 60, 10, 10];
    const one = amountHistogram(amounts, CARBS, 30, 1, "carbs")(ctx(makeDots(10)));
    expect(placed(one)).toHaveLength(8);
    expect(lit(one)).toHaveLength(4);
    const two = amountHistogram(amounts, CARBS, 30, 2, "carbs")(ctx(makeDots(10)));
    expect(lit(two)).toHaveLength(2);
  });

  it("fills the cup with the dots asked for", () => {
    expect(placed(teacup(146)(ctx(makeDots(100))))).toHaveLength(146);
  });

  it("puts the beats between two readings", () => {
    const targets = heartbeats(356)(ctx(makeDots(100)));
    expect(placed(targets)).toHaveLength(358);
  });
});

describe("trivia formations", () => {
  it("spans 62 values in mmol/L and 111 in mg/dL, readings outside left out", () => {
    const dots = makeDots(10);
    const mmol = fineHistogram({ lo: 3.9, hi: 10, steps: 10 }, mmolShown)(ctx(dots));
    expect(placed(mmol)).toHaveLength(20);
    const mgdl = fineHistogram({ lo: 70, hi: 180, steps: 1 }, mgdlShown, [110])(ctx(dots));
    expect(placed(mgdl)).toHaveLength(20);
    expect(lit(mgdl)).toHaveLength(10);
  });

  it("lights the date matches the API sent", () => {
    const days = makeDays(200);
    const targets = dateMatch(days, [126, 34, 3])(ctx(makeDots(100), days.length));
    expect(placed(targets)).toHaveLength(200);
    expect(lit(targets)).toHaveLength(3);
  });

  it("draws each run as a dash of five", () => {
    const runs = [
      { day: 1, minute: 120, value: 6.1, length: 6 },
      { day: 4, minute: 200, value: 5.5, length: 5 },
    ];
    const targets = fiveInARow(runs, (v) => v * MGDL_PER_MMOL)(ctx(makeDots(100)));
    expect(lit(targets)).toHaveLength(10);
  });

  it("leaves an hour with no insulin empty", () => {
    const shares = Array.from({ length: 24 }, (_, h) => (h === 3 ? undefined : 50));
    const dots = makeDots(366);
    const targets = sharedWork(shares)(ctx(dots));
    const perCol = Math.floor(dots.length / 24 / 3) * 3;
    expect(placed(targets)).toHaveLength(perCol * 23);
    expect(placed(targets).filter((t) => t.c === "basal")).toHaveLength((perCol / 2) * 23);
  });

  it("lights the days where noon matched midnight", () => {
    const pairs = [
      { day: 0, midnightMgdl: 110, noonMgdl: 110 },
      { day: 1, midnightMgdl: 90, noonMgdl: 150 },
      { day: 2, midnightMgdl: 140, noonMgdl: 140 },
    ];
    const targets = noonMidnight(pairs, [0, 2])(ctx(makeDots(10)));
    expect(placed(targets)).toHaveLength(3);
    expect(lit(targets)).toHaveLength(2);
  });
});
