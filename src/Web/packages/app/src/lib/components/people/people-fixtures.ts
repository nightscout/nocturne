import {
  GlucoseDirection,
  GlucoseStatus,
  TenantPersonEntryKind,
  type TenantOverviewItem,
  type TenantPersonDetail,
  type TenantReviewHourlyProfile,
  type TenantReviewPerson,
  type TenantReviewResponse,
  type TenantReviewStatistics,
} from "@nocturne/api-client";

const MINUTE_MS = 60_000;

/** Half a minute more than `minutes`, so an age in whole minutes stays the same while a test runs. */
export function minutesAgo(minutes: number): string {
  return new Date(Date.now() - (minutes + 0.5) * MINUTE_MS).toISOString();
}

export function makePerson(overrides: Partial<TenantOverviewItem> = {}): TenantOverviewItem {
  const slug = overrides.slug ?? "alice";
  return {
    tenantId: `id-${slug}`,
    slug,
    displayName: slug.charAt(0).toUpperCase() + slug.slice(1),
    lastReadingAt: minutesAgo(5),
    latest: {
      mgdl: 120,
      delta: 4,
      direction: GlucoseDirection.Flat,
      timestamp: minutesAgo(5),
    },
    status: GlucoseStatus.InRange,
    thresholds: { urgentLow: 54, low: 70, high: 180, urgentHigh: 250 },
    activeAlertCount: 0,
    recentReadings: [
      { timestamp: minutesAgo(60), mgdl: 110 },
      { timestamp: minutesAgo(30), mgdl: 115 },
      { timestamp: minutesAgo(5), mgdl: 120 },
    ],
    therapy: { iob: 1.5, iobKnown: true, cob: 20, cobKnown: true },
    devices: { reservoirUnits: 120, pumpBatteryPercent: 80 },
    attention: [],
    ...overrides,
  };
}

export function makeStatistics(
  overrides: Partial<TenantReviewStatistics> = {}
): TenantReviewStatistics {
  return {
    timeInRange: {
      veryLow: 1,
      low: 3,
      target: 62,
      tightTarget: 40,
      high: 24,
      veryHigh: 10,
      belowRange: 4,
      aboveRange: 34,
    },
    gmi: 7.1,
    coefficientOfVariation: 34,
    cgmActivePercent: 91,
    reliability: { meetsReliabilityCriteria: true, daysOfData: 14 },
    timeInRangeChange: 4,
    thresholds: {
      veryLow: 54,
      low: 70,
      high: 180,
      veryHigh: 250,
      sufficientWear: 70,
    },
    timeBelowRange: 4,
    timeVeryLow: 1,
    timeAboveRange: 34,
    timeVeryHigh: 10,
    gri: 37,
    hourlyProfile: makeHourlyProfile(),
    ...overrides,
  };
}

/** A day whose median dips below range at 03:00 and peaks at 18:00. */
export function makeHourlyProfile(
  overrides: Partial<TenantReviewHourlyProfile> = {}
): TenantReviewHourlyProfile {
  const hours = (at: (hour: number) => number) => Array.from({ length: 24 }, (_, hour) => at(hour));
  return {
    p5: hours((hour) => (hour === 3 ? 48 : 70)),
    p25: hours(() => 100),
    p50: hours((hour) => (hour === 3 ? 65 : hour === 18 ? 190 : 140)),
    p75: hours(() => 180),
    p95: hours((hour) => (hour === 18 ? 320 : 240)),
    lowestMedianHour: 3,
    highestP95Hour: 18,
    lowP5Hours: [3],
    lowMedianHours: [3],
    ...overrides,
  };
}

export function makeReviewEntry(
  person: TenantOverviewItem,
  overrides: Partial<TenantReviewPerson> = {}
): TenantReviewPerson {
  return {
    tenantId: person.tenantId,
    slug: person.slug,
    displayName: person.displayName,
    statistics: makeStatistics(),
    ...overrides,
  };
}

export function makeReview(people: TenantReviewPerson[]): TenantReviewResponse {
  return {
    from: "2026-11-07T00:00:00Z",
    to: "2026-11-21T00:00:00Z",
    previousFrom: "2026-10-24T00:00:00Z",
    previousTo: "2026-11-07T00:00:00Z",
    people,
    thresholds: { veryLow: 54, low: 70, high: 180, veryHigh: 250, sufficientWear: 70 },
    sufficientWear: 70,
  };
}

export function makeDetail(
  person: TenantOverviewItem,
  overrides: Partial<TenantPersonDetail> = {}
): TenantPersonDetail {
  return {
    person,
    readings: [
      { timestamp: minutesAgo(600), mgdl: 95 },
      { timestamp: minutesAgo(300), mgdl: 140 },
      { timestamp: minutesAgo(5), mgdl: 120 },
    ],
    entries: [
      { kind: TenantPersonEntryKind.Bolus, timestamp: minutesAgo(30), units: 4.5 },
      { kind: TenantPersonEntryKind.Carbs, timestamp: minutesAgo(90), grams: 45 },
    ],
    from: minutesAgo(24 * 60),
    to: minutesAgo(0),
    ...overrides,
  };
}

/**
 * A day that is low overnight, in range by day and very high in the evening, so it reaches every
 * glucose range.
 */
export function makeVariedProfile(): TenantReviewHourlyProfile {
  const hours = (at: (hour: number) => number) => Array.from({ length: 24 }, (_, hour) => at(hour));
  const evening = (hour: number) => Math.max(0, 1 - Math.abs(hour - 19) / 5);
  const night = (hour: number) => Math.max(0, 1 - Math.abs(hour - 3) / 3);
  const median = (hour: number) => Math.round(125 + 95 * evening(hour) - 62 * night(hour));
  return {
    p5: hours((hour) => median(hour) - 30 - Math.round(10 * night(hour))),
    p25: hours((hour) => median(hour) - 15),
    p50: hours(median),
    p75: hours((hour) => median(hour) + 25),
    p95: hours((hour) => median(hour) + 60 + Math.round(40 * evening(hour))),
    lowestMedianHour: 3,
    highestP95Hour: 19,
    lowP5Hours: [1, 2, 3, 4, 5],
    lowMedianHours: [3],
  };
}
