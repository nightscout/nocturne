import {
  DayOfWeek,
  LoopAnalysisSeries,
  LowAfterDoseCause,
  MealAnnouncementStyle,
  RecurringEventBreakdownKind,
  RecurringEventKind,
  RecurringEventNotCheckedReason,
  RecurringEventsWithheldReason,
  RecurringEventTimeOfDay,
  type RecurringEventResult,
  type RecurringEventsRange,
  type RecurringEventsReport,
} from "#lib/api/index.js";

const MINUTE = 60_000;
const HOUR = 60 * MINUTE;

function hours(...at: number[]): number[] {
  const counts = Array.from({ length: 24 }, () => 0);
  for (const hour of at) counts[hour]++;
  return counts;
}

function event(
  kind: RecurringEventKind,
  overrides: Partial<RecurringEventResult> = {}
): RecurringEventResult {
  return {
    kind,
    mealsPartlyLogged: false,
    count: 0,
    perWeek: 0,
    byHour: hours(),
    occurrences: [],
    ...overrides,
  };
}

/** A week with lows after a dose and long highs found, one rule not checked and the rest not found. */
export function recurringEventsRange(): RecurringEventsRange {
  return {
    from: "2026-06-09T14:00:00Z",
    to: "2026-06-16T14:00:00Z",
    glucoseCoverage: 0.94,
    mealAnnouncement: { style: MealAnnouncementStyle.Partial },
    events: [
      event(RecurringEventKind.LowAfterDose, {
        count: 3,
        perWeek: 3,
        byHour: hours(14, 15, 22),
        breakdown: {
          kind: RecurringEventBreakdownKind.Cause,
          of: 3,
          buckets: [
            { count: 2, share: 0.667, cause: LowAfterDoseCause.CorrectionBolus },
            { count: 1, share: 0.333, cause: LowAfterDoseCause.MealBolus },
          ],
        },
        occurrences: [
          {
            at: "2026-06-15T12:00:00Z",
            date: "2026-06-15",
            time: "22:00",
            nadir: 62,
            minutes: 25,
            cause: LowAfterDoseCause.CorrectionBolus,
            hoursAfterDose: 2.5,
          },
          {
            at: "2026-06-13T05:00:00Z",
            date: "2026-06-13",
            time: "15:00",
            nadir: 58,
            minutes: 40,
            cause: LowAfterDoseCause.MealBolus,
            hoursAfterDose: 3,
          },
          {
            at: "2026-06-11T04:00:00Z",
            date: "2026-06-11",
            time: "14:00",
            nadir: 65,
            minutes: 20,
            cause: LowAfterDoseCause.CorrectionBolus,
            hoursAfterDose: 1.75,
          },
        ],
      }),
      event(RecurringEventKind.LongHigh, {
        count: 2,
        perWeek: 2,
        byHour: hours(10, 19),
        breakdown: {
          kind: RecurringEventBreakdownKind.TimeOfDay,
          of: 2,
          buckets: [
            { count: 1, share: 0.5, timeOfDay: RecurringEventTimeOfDay.Morning },
            { count: 1, share: 0.5, timeOfDay: RecurringEventTimeOfDay.Evening },
          ],
        },
        occurrences: [
          {
            at: "2026-06-14T09:00:00Z",
            date: "2026-06-14",
            time: "19:00",
            mean: 232,
            peak: 260,
            minutes: 210,
          },
          {
            at: "2026-06-12T00:00:00Z",
            date: "2026-06-12",
            time: "10:00",
            mean: 214,
            peak: 241,
            minutes: 190,
            siteDay: 3,
          },
        ],
      }),
      event(RecurringEventKind.OvernightLow),
      event(RecurringEventKind.EarlyMorningRise),
      event(RecurringEventKind.RiseAfterMeal, { mealsPartlyLogged: true }),
      event(RecurringEventKind.LateRiseAfterMeal, { mealsPartlyLogged: true }),
      event(RecurringEventKind.RiseWithoutCarbs),
      event(RecurringEventKind.DropDuringExercise, {
        notCheckedReason: RecurringEventNotCheckedReason.NoGlucose,
      }),
    ],
  };
}

export function recurringEventsResponse(
  overrides: Partial<RecurringEventsReport> = {}
): RecurringEventsReport {
  return {
    historyClamped: false,
    historyWindowHours: 24,
    primaryRange: { startDate: "2026-06-10", endDate: "2026-06-16", shortened: false },
    appliedFilters: { days: [DayOfWeek.Monday], excludeIllness: true, excludeOpenLoop: true },
    ignoredFilters: [],
    withheldSeries: [],
    unavailableFilters: [],
    profileNames: ["Default"],
    primary: recurringEventsRange(),
    rules: {
      lowMgdl: 70,
      highMgdl: 180,
      episodeMs: 15 * MINUTE,
      doseLookbackMs: 4 * HOUR,
      bolusBeforeLowMs: 15 * MINUTE,
      riseBeforeLowMs: 30 * MINUTE,
      riseAutomaticBolusUnits: 1,
      riseBolusBeforeMs: HOUR,
      riseBolusAfterMs: 15 * MINUTE,
      riseAutomaticBolusMs: 2 * HOUR,
      carbsAfterDoseMs: 15 * MINUTE,
      mealBolusCarbsBeforeMs: 30 * MINUTE,
      mealBolusCarbsAfterMs: 15 * MINUTE,
      overnightFromHour: 0,
      overnightToHour: 6,
      earlyRiseFromHour: 3,
      earlyRiseToHour: 8,
      earlyRiseCutoffFromHour: 1,
      earlyRiseMgdl: 50,
      earlyRiseFastMgdl: 45,
      earlyRiseFastWithinMs: 30 * MINUTE,
      earlyRiseMinimumWindowMs: 2 * HOUR,
      earlyRiseMinimumReadingShare: 0.6,
      longHighMs: 3 * HOUR,
      longHighCarbFreeBeforeMs: HOUR,
      siteChangeLookbackMs: 240 * HOUR,
      mealMergeMs: 30 * MINUTE,
      mealMinimumGrams: 10,
      mealRiseMgdl: 60,
      mealRiseWindowMs: 2 * HOUR,
      mealStartReadingMs: 20 * MINUTE,
      lateRiseMinimumGrams: 20,
      lateRiseInRangeAtMs: 2 * HOUR,
      lateRiseReadingToleranceMs: 15 * MINUTE,
      lateRiseFromMs: 3 * HOUR,
      lateRiseToMs: 6 * HOUR,
      lateRiseCarbFreeFromMs: 30 * MINUTE,
      riseAboveRangeWithinMs: 2 * HOUR,
      exerciseDropMgdl: 50,
      exerciseDropWithinMs: HOUR,
      exerciseAfterMs: HOUR,
      exerciseAfterLowMs: 30 * MINUTE,
      exerciseIobUnits: 2,
    },
    ...overrides,
  };
}

export const WITHHELD_RECURRING_EVENTS: Partial<RecurringEventsReport> = {
  withheldReason: RecurringEventsWithheldReason.ReadScopes,
  withheldSeries: [LoopAnalysisSeries.RecurringEvents],
  primary: undefined,
  comparison: undefined,
};
