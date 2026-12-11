// Slide payloads for the year-in-review tests, one per kind.
import {
  WrappedArchetype,
  WrappedGrowthFigure,
  WrappedLandmark,
  WrappedRoute,
  WrappedSlideKind,
  WrappedTraitId,
  type WrappedSlide,
} from "@nocturne/api-client";

const K = WrappedSlideKind;

export const trace = Array.from({ length: 288 }, (_, k) => 100 + Math.sin(k / 20) * 40);
export const night = trace.slice(0, 108);

/** One payload per kind, with values a test can look for and a year's worth of size. */
export const PAYLOADS: Partial<
  Record<WrappedSlideKind, Omit<WrappedSlide, "kind" | "chapter" | "seconds">>
> = {
  [K.Cover]: { cover: { chapters: [] } },
  [K.Readings]: { readings: { count: 98_765 } },
  [K.Kit]: { kit: { sensors: 36, sites: 120 } },
  [K.Decisions]: { decisions: { doses: 1_234, meals: 987 } },
  [K.Loop]: { loop: { changes: 54_321, unannounced: 41 } },
  [K.SharedWork]: {
    sharedWork: {
      nightLoopPercent: 71,
      dayYouPercent: 64,
      hourlyLoopShare: Array.from({ length: 24 }, (_, h) => 30 + h),
    },
  },
  [K.BestDay]: {
    bestDay: {
      date: "2026-03-14",
      tirPercent: 100,
      trace,
      low: { mgdl: 77, minute: 300 },
      high: { mgdl: 171, minute: 800 },
    },
  },
  [K.LongestRun]: {
    longestRun: {
      hours: 52,
      start: "2026-05-01T08:00:00",
      end: "2026-05-03T12:00:00",
      trace,
      runFrom: 10,
      runTo: 200,
    },
  },
  [K.FullDays]: { fullDays: { count: 8 } },
  [K.BestMonth]: {
    bestMonth: { month: 9, tirPercent: 82, monthTir: Array.from({ length: 12 }, () => 70) },
  },
  [K.GoldenHour]: { goldenHour: { hour: 7, tirPercent: 87 } },
  [K.Weekday]: { weekday: { weekday: 6, tirPercent: 83 } },
  [K.TypicalDay]: { typicalDay: { date: "2026-06-02", trace } },
  [K.Archetype]: {
    archetype: {
      archetype: WrappedArchetype.WeekendRider,
      traits: [
        { id: WrappedTraitId.WeekendTir, value: 79 },
        { id: WrappedTraitId.Cv, value: 31 },
      ],
    },
  },
  [K.SteadyMeals]: { steadyMeals: { count: 212, percent: 44.4, curves: [] } },
  [K.PreBolus]: {
    preBolus: { count: 160, typicalMinutes: 14, percent: 61.2, leadMinutes: [10, 15, 20] },
  },
  [K.Walks]: {
    walks: {
      count: 48,
      smallerRiseMgdl: 36,
      percent: 22.5,
      withWalk: night.slice(0, 37),
      without: night.slice(0, 37),
    },
  },
  [K.Favourite]: { favourite: { value: 5.8, times: 2_345 } },
  [K.NeverSeen]: { neverSeen: { value: 9.7, seen: 61, of: 62 } },
  [K.RepeatedDigits]: {
    repeatedDigits: {
      values: [5.5, 6.6, 7.7],
      labels: [5.5, 6.6, 7.7],
      counts: [40, 50, 60],
      times: 150,
    },
  },
  [K.DateMatch]: { dateMatch: { count: 6, days: [10, 40], example: { day: 40, value: 10.2 } } },
  [K.ClockMatch]: { clockMatch: { count: 12, matches: [], example: { minute: 750, value: 12.3 } } },
  [K.NoonMidnight]: { noonMidnight: { count: 9, pairs: [], matchedDays: [3, 4] } },
  [K.FiveInARow]: {
    fiveInARow: { count: 14, runs: [], example: { day: 3, minute: 600, value: 6.2 } },
  },
  [K.Milestone]: { milestone: { nth: 100_000, at: "2026-08-19T14:35:00", mgdl: 99 } },
  [K.FlattestHour]: { flattestHour: { date: "2026-04-04", startMinute: 180, movedMgdl: 4, trace } },
  [K.CarbNumber]: { carbNumber: { grams: 45, times: 88, amounts: [45, 30, 60] } },
  [K.SignatureBolus]: { signatureBolus: { units: 2.5, times: 70, sizes: [2.5, 3, 1] } },
  [K.Teacup]: { teacup: { units: 14_000, millilitres: 140 } },
  [K.Tower]: {
    tower: {
      readings: 98_765,
      metres: 98.8,
      landmark: WrappedLandmark.StatueOfLiberty,
      landmarkMetres: 93,
    },
  },
  [K.Steps]: {
    steps: {
      total: 3_200_000,
      km: 2_300,
      route: WrappedRoute.ParisToRome,
      routeKm: 1_420,
      daily: [],
    },
  },
  [K.TimeZones]: { timeZones: { count: 3, home: "Europe/London", zones: [], trips: [] } },
  [K.Heartbeats]: { heartbeats: { total: 37_000_000, perReading: 370 } },
  [K.Compression]: { compression: { count: 23 } },
  [K.BestNight]: { bestNight: { date: "2026-02-10", trace: night, tirPercent: 100 } },
  [K.SleptSteady]: { sleptSteady: { hour: 3, asleepFromMinute: 1380, asleepToMinute: 420 } },
  [K.BusyNight]: {
    busyNight: {
      date: "2026-07-07",
      trace: night,
      changes: [{ minute: 30, up: true }],
      wakeMgdl: 110,
    },
  },
  [K.Growth]: { growth: { figure: WrappedGrowthFigure.TimeInRange, from: 58, to: 70 } },
  [K.ComingBack]: { comingBack: { lows: 120, medianMinutes: 18, recoveries: [12, 18, 30] } },
  [K.Crew]: {
    crew: {
      people: [{ name: "Alex Moreno" }, { name: "Sam Okafor" }, { name: "Priya Shah" }],
      total: 3,
      alerts: 40,
      hero: { name: "Sam Okafor", times: 30, medianSeconds: 45 },
    },
  },
  [K.Lineup]: { lineup: { devices: [{ name: "Dexcom G7" }], since: "2024-02-04" } },
};
