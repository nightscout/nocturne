import { describe, expect, it } from "vitest";
import type { WrappedDay } from "@nocturne/api-client";
import type { BuildContext, FieldDot, Target } from "../engine/dot-field.svelte.js";
import {
  bolusTiming,
  calendar,
  dayClock,
  dotItems,
  litStars,
  monthSwarm,
  paintOf,
  perDot,
  recoveries,
  sensors,
  trace,
  waffle100,
  wafflePer,
  waffles,
  weekdayOfIso,
  weekdaySwarm,
  windowMonths,
  yearRing,
} from "./formations.js";
import {
  busyNight,
  hourColumns,
  tower,
  typicalDay,
  walkTrail,
  zoneYear,
} from "./more-formations.js";
import {
  CARBS,
  VESSELS,
  amountHistogram,
  clockMatches,
  fillPercent,
  heartbeats,
  vessel,
  vesselFor,
  vesselRows,
} from "./odd-formations.js";
import {
  columnCounts,
  columnQuotas,
  countHistogram,
  countScale,
  dateMatch,
  columnLabels,
  fineX,
  fiveInARow,
  noonMidnight,
  sharedWork,
  ticksEvery,
  windowScale,
} from "./trivia-formations.js";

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

/** One window day per date from `from` (1 January 2026, a Thursday, unless given). */
function makeDays(
  count: number,
  tir: (i: number) => number | undefined = () => 80,
  from = Date.UTC(2026, 0, 1)
): WrappedDay[] {
  return Array.from({ length: count }, (_, i) => {
    const date = new Date(from + i * 86_400_000).toISOString().slice(0, 10);
    const tirPercent = tir(i);
    return { day: i, date, tirPercent, full: tirPercent === 100, coverage: 1 };
  });
}

function ctx(dots: FieldDot[], days = 365): BuildContext {
  return { w: 300, h: 200, dots, days, range: RANGE, skyAt: (i) => ({ x: i, y: i }) };
}

const placed = (targets: (Target | null)[]) => targets.filter((t): t is Target => t !== null);
const lit = (targets: (Target | null)[]) => placed(targets).filter((t) => t.c === "accent");

/** Every placed dot lies in the box, `w` by `h`. */
function expectInside(targets: (Target | null)[], w = 300, h = 200) {
  for (const t of placed(targets)) {
    expect(t.x).toBeGreaterThanOrEqual(0);
    expect(t.x).toBeLessThanOrEqual(w);
    expect(t.y).toBeGreaterThanOrEqual(0);
    expect(t.y).toBeLessThanOrEqual(h);
  }
}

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

  it("reads weekdays from ISO dates", () => {
    expect(weekdayOfIso("2026-01-01")).toBe(3);
    expect(weekdayOfIso("2026-01-05")).toBe(0);
  });

  it("reads the window's months in its own order, from 1 December to 30 November", () => {
    const months = windowMonths(makeDays(365, undefined, Date.UTC(2025, 11, 1)));
    expect(months.map((m) => m.month)).toEqual([12, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11]);
    expect(months.slice(0, 4).map((m) => m.at)).toEqual([0, 31, 62, 90]);
    expect(months.at(-1)?.at).toBe(335);
  });
});

describe("dot formations", () => {
  it("places every dot on the year ring", () => {
    const dots = makeDots(10);
    expect(placed(yearRing(365)(ctx(dots)))).toHaveLength(dots.length);
  });

  it("spreads a month of data around the whole ring when it fits the ring to the data", () => {
    const dots = makeDots(30).map((d) => ({ ...d, day: d.day + 306 }));
    const angles = (targets: (Target | null)[]) =>
      placed(targets).map((t) => Math.atan2(t.y - 100, t.x - 150));
    const spread = (a: number[]) => Math.max(...a) - Math.min(...a);
    expect(spread(angles(yearRing(365)(ctx(dots))))).toBeLessThan(1);
    expect(spread(angles(yearRing(365, 1.5, true)(ctx(dots))))).toBeGreaterThan(6);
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
    expect(placed(walkTrail(daily)(ctx(makeDots(10))))).toHaveLength(3);
    expect(placed(walkTrail([])(ctx(makeDots(10))))).toHaveLength(0);
  });

  it("puts each day's readings in the zone of that day", () => {
    const dots = makeDots(10);
    const trips = [{ zone: "Asia/Tokyo", fromDay: 2, toDay: 3 }];
    const targets = zoneYear(
      ["Australia/Perth", "Asia/Tokyo", "Australia/Sydney"],
      "Australia/Sydney",
      trips
    )(ctx(dots, 10));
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
      (v) => v * MGDL_PER_MMOL
    )(ctx(dots));
    expect(lit(mmol)).toHaveLength(2);
    const mgdl = clockMatches([{ day: 1, minute: 83, value: 123 }], (v) => v)(ctx(dots));
    expect(lit(mgdl)).toHaveLength(1);
  });

  it("groups amounts into dots and lights the favourite column", () => {
    const amounts = [30, 30, 30, 30, 45, 60, 10, 10];
    const one = amountHistogram(amounts, amounts.length, CARBS, 30, 1, "carbs")(ctx(makeDots(10)));
    expect(placed(one)).toHaveLength(8);
    expect(lit(one)).toHaveLength(4);
    const two = amountHistogram(amounts, amounts.length, CARBS, 30, 2, "carbs")(ctx(makeDots(10)));
    expect(lit(two)).toHaveLength(2);
  });

  it("scales a thinned list of amounts back up to its total", () => {
    const sample = [30, 30, 45, 60];
    const targets = amountHistogram(sample, 400, CARBS, 30, 50, "carbs")(ctx(makeDots(100)));
    // 400 entries at 50 a dot: the 30 g column holds half of them, so 4 dots.
    expect(lit(targets)).toHaveLength(4);
    expect(placed(targets)).toHaveLength(8);
    expectInside(targets);
  });

  it("puts the beats between two readings", () => {
    const targets = heartbeats(356)(ctx(makeDots(100)));
    expect(placed(targets)).toHaveLength(358);
  });
});

describe("trivia formations", () => {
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

describe("charts drawn per day", () => {
  // Data from 1 October only: 64 days with data, four dots each, in a window of 337 days.
  const DATA_FROM = 273;
  const late = (i: number) => i >= DATA_FROM;

  it("gives each dot an item, keeping the ones a chart must show and thinning the rest evenly", () => {
    expect(dotItems(5, 8)).toEqual([0, 1, 2, 3, 4, undefined, undefined, undefined]);
    expect(dotItems(10, 4, undefined, (i) => i === 9)).toEqual([0, 3, 6, 9]);
    expect(dotItems(6, 6, (i) => i % 2 === 0)).toEqual([0, 2, 4, undefined, undefined, undefined]);
  });

  it("puts December first in a window that starts on 1 December", () => {
    const days = makeDays(365, undefined, Date.UTC(2025, 11, 1));
    const december = monthSwarm(days, 12)(ctx(makeDots(365), days.length));
    const november = monthSwarm(days, 11)(ctx(makeDots(365), days.length));
    const lastColumn = (300 / 12) * 11;
    expect(Math.max(...lit(december).map((t) => t.x))).toBeLessThan(300 / 12);
    expect(Math.min(...lit(november).map((t) => t.x))).toBeGreaterThan(lastColumn);
  });

  it("draws the best month when the data starts late in the year", () => {
    const days = makeDays(337, (i) => (late(i) ? 80 : undefined));
    const targets = monthSwarm(days, 11)(ctx(makeDots(64), days.length));
    expect(placed(targets)).toHaveLength(64);
    expect(lit(targets)).toHaveLength(30);
    expectInside(targets);
  });

  it("draws the weekday swarm when the data starts late in the year", () => {
    const days = makeDays(337, (i) => (late(i) ? 80 : undefined));
    const targets = weekdaySwarm(days, 1)(ctx(makeDots(64), days.length));
    expect(placed(targets)).toHaveLength(64);
    expect(lit(targets).length).toBeGreaterThan(8);
  });

  it("draws the full days at the end of the year", () => {
    const days = makeDays(337, (i) => (late(i) ? (i % 7 === 0 ? 100 : 80) : undefined));
    const full = days.filter((d) => d.full).length;
    const targets = calendar(days)(ctx(makeDots(64), days.length));
    expect(placed(targets)).toHaveLength(64);
    expect(lit(targets)).toHaveLength(full);
  });

  it("keeps every matched date when the window has more days than dots", () => {
    const days = makeDays(337);
    const targets = dateMatch(days, [300, 330])(ctx(makeDots(64), days.length));
    expect(placed(targets)).toHaveLength(256);
    expect(lit(targets)).toHaveLength(2);
  });

  it("keeps every matched noon and midnight when there are more days than dots", () => {
    const pairs = Array.from({ length: 300 }, (_, day) => ({
      day,
      midnightMgdl: 100,
      noonMgdl: 120,
    }));
    const targets = noonMidnight(pairs, [250, 299])(ctx(makeDots(25)));
    expect(placed(targets)).toHaveLength(100);
    expect(lit(targets)).toHaveLength(2);
  });

  it("walks to the end of the route when the steps start late in the year", () => {
    const daily = Array.from({ length: 337 }, (_, i) => (late(i) ? 9000 : undefined));
    const targets = walkTrail(daily)(ctx(makeDots(64), daily.length));
    expect(placed(targets)).toHaveLength(64);
    expect(Math.max(...placed(targets).map((t) => t.x))).toBeCloseTo(0.94 * 300);
  });
});

describe("waffles", () => {
  it("keeps every dot inside its box, however tall the column", () => {
    const dots = makeDots(366);
    expectInside(
      waffles(
        [
          { n: 1100, c: "insulin" },
          { n: 0, c: "carbs" },
        ],
        16
      )(ctx(dots))
    );
    expectInside(waffles([{ n: 1300, c: "basal" }], 30)(ctx(dots)));
  });

  it("picks a count per dot that keeps the tallest column within its rows", () => {
    const per = wafflePer([1100, 0], 16, 1464);
    expect(per).toBe(5);
    expect(Math.ceil(1100 / per / 16)).toBeLessThanOrEqual(22);
    expect(wafflePer([120, 80], 16, 1464)).toBe(1);
    expect(wafflePer([4380, 3104], 16, 1300)).toBe(20);
  });

  it("gives both the doses and the meals their dots", () => {
    const dots = makeDots(365);
    const per = wafflePer([2529, 2818], 16, dots.length);
    expect(per).toBe(10);
    const targets = waffles(
      [
        { n: Math.ceil(2529 / per), c: "insulin" },
        { n: Math.ceil(2818 / per), c: "carbs" },
      ],
      16
    )(ctx(dots));
    expect(placed(targets).filter((t) => t.c === "insulin")).toHaveLength(253);
    expect(placed(targets).filter((t) => t.c === "carbs")).toHaveLength(282);
    expectInside(targets);
  });
});

describe("the vessel", () => {
  it("picks the smallest vessel that holds the insulin, and the share of it filled", () => {
    expect(vesselFor(1)).toEqual({ id: "teaspoon", ml: 5, fill: 0.2 });
    expect(vesselFor(10)).toMatchObject({ id: "tablespoon", ml: 15 });
    expect(vesselFor(10).fill).toBeCloseTo(2 / 3);
    expect(vesselFor(150)).toEqual({ id: "teacup", ml: 200, fill: 0.75 });
    expect(vesselFor(200)).toEqual({ id: "teacup", ml: 200, fill: 1 });
    expect(vesselFor(365)).toMatchObject({ id: "teapot", ml: 1000 });
    expect(vesselFor(50_000)).toEqual({ id: "bucket", ml: 10_000, fill: 1 });
  });

  it("lists the vessels smallest first", () => {
    const sizes = VESSELS.map((v) => v.ml);
    expect([...sizes].sort((a, b) => a - b)).toEqual(sizes);
  });

  it("writes the fill as a percent to 5, never 0 for some insulin", () => {
    expect(fillPercent(0)).toBe(0);
    expect(fillPercent(0.01)).toBe(5);
    expect(fillPercent(0.66)).toBe(65);
    expect(fillPercent(1)).toBe(100);
  });

  it("fills to the share of its height, at one dot size whatever the volume", () => {
    const dots = makeDots(366);
    const rows = vesselRows(dots.length);
    const quarter = placed(vessel(vesselFor(2500).fill)(ctx(dots)));
    const full = placed(vessel(1)(ctx(dots)));
    expect(full).toHaveLength(rows * 18);
    expect(Math.abs(quarter.length - full.length / 4)).toBeLessThanOrEqual(18);
    expect(new Set([...quarter, ...full].map((t) => t.r)).size).toBe(1);
    expectInside(full);
    const pitch =
      (Math.max(...full.map((t) => t.y)) - Math.min(...full.map((t) => t.y))) / (rows - 1);
    const quarterRows =
      (Math.max(...quarter.map((t) => t.y)) - Math.min(...quarter.map((t) => t.y))) / pitch + 1;
    expect(Math.abs(quarterRows - rows / 4)).toBeLessThanOrEqual(1);
  });

  it("shows a teaspoon of insulin as a fifth of a teaspoon, not a full vessel", () => {
    const dots = makeDots(366);
    const full = vesselRows(dots.length) * 18;
    const fifth = placed(vessel(vesselFor(1).fill)(ctx(dots))).length;
    expect(Math.abs(fifth - full / 5)).toBeLessThanOrEqual(1);
  });
});

describe("the count histogram", () => {
  const MMOL = { lo: 3.9, hi: 10, steps: 10 };
  const columnOfX = (x: number) => Math.round((x / 300) * 62 - 0.5);

  /** The year's counts in mmol/L from 3.9: every value seen, but for 5.0. */
  function yearCounts() {
    const counts = Array.from({ length: 62 }, (_, k) => 50 + k);
    counts[11] = 0;
    return { histogramFrom: 3.9, histogramStep: 0.1, counts };
  }

  it("shares the dots out one for every value seen, then by count, never more than the readings", () => {
    expect(columnQuotas([0, 10, 30, 0, 60], 20)).toEqual([0, 2, 6, 0, 12]);
    expect(columnQuotas([0, 1, 2, 0, 1], 100)).toEqual([0, 1, 2, 0, 1]);
    expect(columnQuotas([5, 1, 9], 2)).toEqual([1, 0, 1]);
  });

  it("draws a gap only where the year has no readings, whatever the sample holds", () => {
    // The sample sits on two values, so only the year's counts can fill the other columns.
    const dots = makeDots(100).map((d, i) => ({ ...d, mgdl: i % 2 === 0 ? 100 : 120 }));
    const targets = countHistogram(MMOL, yearCounts(), (v) => v * MGDL_PER_MMOL)(ctx(dots));
    const columns = new Set(placed(targets).map((t) => columnOfX(t.x)));
    expect(columns.size).toBe(61);
    expect(columns.has(11)).toBe(false);
    expectInside(targets);
  });

  it("lights only the column of the value it names", () => {
    const targets = countHistogram(
      MMOL,
      yearCounts(),
      (v) => v * MGDL_PER_MMOL,
      [6.1]
    )(ctx(makeDots(100)));
    const columns = new Set(lit(targets).map((t) => columnOfX(t.x)));
    expect([...columns]).toEqual([22]);
  });

  it("draws each column as tall as its count", () => {
    const targets = countHistogram(
      MMOL,
      yearCounts(),
      (v) => v * MGDL_PER_MMOL
    )(ctx(makeDots(366)));
    const heightOf = (column: number) =>
      200 -
      Math.min(
        ...placed(targets)
          .filter((t) => columnOfX(t.x) === column)
          .map((t) => t.y)
      );
    const tallest = heightOf(61);
    expect(tallest).toBeGreaterThan(190);
    expect(heightOf(0) / tallest).toBeCloseTo(50 / 111, 1);
  });

  it("reads mg/dL counts that start below the chart's range", () => {
    const counts = Array.from({ length: 261 }, () => 0);
    counts[110 - 40] = 5;
    counts[150 - 40] = 3;
    const year = { histogramFrom: 40, histogramStep: 1, counts };
    const targets = countHistogram(
      { lo: 70, hi: 180, steps: 1 },
      year,
      (v) => v,
      [110]
    )(ctx(makeDots(10)));
    expect(placed(targets)).toHaveLength(8);
    expect(lit(targets)).toHaveLength(5);
  });

  it("takes its scale from the counts the API sent, a column per value while they fit", () => {
    expect(
      countScale(
        { histogramFrom: 3.9, histogramStep: 0.1, counts: new Array<number>(30).fill(0) },
        10
      )
    ).toEqual({
      lo: 3.9,
      hi: 6.8,
      steps: 10,
    });
  });

  it("puts several values in a column when the counts hold more than fit, on round values", () => {
    expect(
      countScale(
        { histogramFrom: 2.2, histogramStep: 0.1, counts: new Array<number>(145).fill(0) },
        10
      )
    ).toEqual({
      lo: 2,
      hi: 16.9,
      steps: 10,
      fold: 5,
    });
    const mgdl = countScale(
      { histogramFrom: 40, histogramStep: 1, counts: new Array<number>(261).fill(0) },
      1
    );
    expect(mgdl).toEqual({ lo: 40, hi: 309, steps: 1, fold: 10 });
    expect(
      columnCounts(mgdl, {
        histogramFrom: 40,
        histogramStep: 1,
        counts: new Array<number>(261).fill(1),
      })
    ).toHaveLength(27);
  });

  it("puts the favourite in the middle of its column", () => {
    const year = { histogramFrom: 40, histogramStep: 1, counts: new Array<number>(261).fill(0) };
    expect(countScale(year, 1, 110)).toEqual({ lo: 35, hi: 304, steps: 1, fold: 10 });
  });

  it("sums the values of a folded column and keeps the axis true to the values", () => {
    const counts = new Array<number>(261).fill(1);
    counts[110 - 40] = 162;
    const year = { histogramFrom: 40, histogramStep: 1, counts };
    const scale = countScale(year, 1, 110);
    const columns = columnCounts(scale, year);
    // 35 to 44 holds 40 to 44 only; 105 to 114 holds the favourite.
    expect(columns[0]).toBe(5);
    expect(columns[7]).toBe(9 + 162);
    expect(fineX(scale, 35)).toBeCloseTo(0.5 / 270);
    expect(fineX(scale, 110)).toBeCloseTo(75.5 / 270);
  });

  it("lights the whole column that holds the favourite, the tallest on the chart", () => {
    const counts = Array.from({ length: 261 }, (_, k) => 20 + (k % 9));
    counts[110 - 40] = 400;
    const year = { histogramFrom: 40, histogramStep: 1, counts };
    const scale = countScale(year, 1, 110);
    const targets = countHistogram(scale, year, (v) => v, [110])(ctx(makeDots(64)));
    const columnOfX = (x: number) => Math.floor((x / 300) * 27);
    const bright = lit(targets);
    expect(new Set(bright.map((t) => columnOfX(t.x)))).toEqual(new Set([7]));
    const top = Math.min(...placed(targets).map((t) => t.y));
    expect(Math.min(...bright.map((t) => t.y))).toBe(top);
    expect(bright.every((t) => t.r > 3)).toBe(true);
  });

  it("lights only the lit values' share of a folded column for repeated digits", () => {
    const counts = new Array<number>(147).fill(10);
    const year = { histogramFrom: 54, histogramStep: 1, counts };
    const scale = countScale(year, 1);
    expect(scale.fold).toBe(5);
    const targets = countHistogram(scale, year, (v) => v, [101], "readings")(ctx(makeDots(64)));
    const columnOfX = (x: number) => Math.floor((x / 300) * columnCounts(scale, year).length);
    const column = Math.floor((101 - scale.lo) / 5);
    const inColumn = placed(targets).filter((t) => columnOfX(t.x) === column);
    const bright = lit(targets);
    expect(bright.length).toBeGreaterThan(0);
    expect(bright.length).toBeLessThan(inColumn.length);
    expect(bright.every((t) => columnOfX(t.x) === column)).toBe(true);
    // The bright dots sit at the bottom of their column.
    const lowestUnlit = Math.max(...inColumn.filter((t) => t.c !== "accent").map((t) => t.y));
    expect(Math.min(...bright.map((t) => t.y))).toBeGreaterThan(lowestUnlit);
  });

  it("shows a one-value column for each value around the one never seen", () => {
    const year = { histogramFrom: 70, histogramStep: 1, counts: new Array<number>(111).fill(3) };
    expect(windowScale(year, 1, 150)).toEqual({ lo: 130, hi: 169, steps: 1 });
    expect(windowScale(year, 1, 175)).toEqual({ lo: 141, hi: 180, steps: 1 });
    expect(windowScale(year, 1, 72)).toEqual({ lo: 70, hi: 109, steps: 1 });
    expect(ticksEvery({ lo: 130, hi: 169, steps: 1 }, 10)).toEqual([130, 140, 150, 160]);
    expect(ticksEvery({ lo: 4.6, hi: 8.5, steps: 10 }, 1)).toEqual([5, 6, 7, 8]);
  });

  it("puts each label over the middle of the column that holds its value", () => {
    const counts = Array.from({ length: 81 }, () => 20);
    const year = { histogramFrom: 3, histogramStep: 0.1, counts };
    const values = [2.2, 3.3, 4.4, 5.5, 6.6, 7.7, 8.8, 9.9];
    const scale = countScale(year, 10);
    expect(scale.fold).toBeGreaterThan(1);
    const targets = countHistogram(
      scale,
      year,
      (v) => v * 18,
      values,
      "readings"
    )(ctx(makeDots(400)));
    const columns = [...new Set(lit(targets).map((t) => t.x))].sort((a, b) => a - b);

    const labels = columnLabels(scale, values);

    expect(labels.map((l) => l.value)).toEqual(values.slice(1));
    expect(columns).toHaveLength(labels.length);
    labels.forEach((l, i) => expect(l.x * 300).toBeCloseTo(columns[i]!, 6));
  });

  it("raises every second label where they are too close for a phone", () => {
    const scale = { lo: 50, hi: 199, steps: 1, fold: 5 };
    expect(columnLabels(scale, [99, 111, 121, 131, 161]).map((l) => l.raised)).toEqual([
      false,
      false,
      true,
      false,
      false,
    ]);
  });

  it("lights a favourite above 11.0 mmol/L with dots in its column", () => {
    // Counts from 3.0 to 12.4 mmol/L, the most of them at 11.4.
    const counts = Array.from({ length: 95 }, (_, k) => 20 + (k % 7));
    counts[84] = 400;
    const year = { histogramFrom: 3, histogramStep: 0.1, counts };
    const scale = countScale(year, 10, 11.4);
    expect(scale).toEqual({ lo: 2.7, hi: 12.6, steps: 10, fold: 5 });
    const targets = countHistogram(
      scale,
      year,
      (v) => v * MGDL_PER_MMOL,
      [11.4]
    )(ctx(makeDots(100)));
    expect(lit(targets).length).toBeGreaterThan(0);
    for (const t of lit(targets)) expect(t.x).toBeCloseTo(fineX(scale, 11.4) * 300);
  });
});
