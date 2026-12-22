/**
 * Remote function for the packing calculator tool.
 *
 * Fetches TDD averages and device event intervals server-side
 */
import { getRequestEvent, query } from "$app/server";
import type { TimeZoneUnavailableReason } from "#lib/api/index.js";
import { getDailyBasalBolusReport } from "#lib/api/reports.remote.js";

/** The days before today that the dose average looks at. */
const DOSE_HISTORY_DAYS = 14;

/**
 * Get packing hints: the average TDD of the complete days in the 14 days before today, and device
 * event change intervals from 90-day history. `avgTdd` is null when no day is complete, when the
 * read failed (`doseHistoryFailed`), and when there is no time zone to cut days in
 * (`timeZoneUnavailableReason`).
 */
export const getPackingHints = query(async () => {
  const { locals } = getRequestEvent();

  if (!locals.isAuthenticated) locals.answerUnauthorizedQuery();

  const { apiClient } = locals;
  const now = new Date();
  let avgTdd: number | null = null;
  let completeDays = 0;
  let doseHistoryFailed = false;
  let timeZoneUnavailableReason: TimeZoneUnavailableReason | null = null;

  try {
    // Today and the day before the history are not averaged. The server reads them to see that the
    // records run through the days beside them.
    const doses = await getDailyBasalBolusReport({ days: DOSE_HISTORY_DAYS + 2 });
    avgTdd = doses.completeDayAverageTdd ?? null;
    completeDays = doses.completeDays ?? 0;
    timeZoneUnavailableReason = doses.timeZoneUnavailableReason ?? null;
  } catch (err) {
    console.error("Error loading the dose history for packing hints:", err);
    doseHistoryFailed = true;
  }

  // Fetch 90-day device events for interval hints
  const ninetyDaysAgo = new Date(now);
  ninetyDaysAgo.setDate(ninetyDaysAgo.getDate() - 90);
  const eventIntervals: Record<string, number> = {};

  try {
    const events = await apiClient.deviceEvent.getAll(
      ninetyDaysAgo.toISOString(),
      now.toISOString(),
      500,
      0,
      "timestamp_asc"
    );

    // Group events by type and compute average intervals
    const eventsByType: Record<string, Date[]> = {};
    for (const event of events.data ?? []) {
      const eventType = event.eventType;
      if (!eventType || !event.timestamp) continue;
      if (!eventsByType[eventType]) eventsByType[eventType] = [];
      eventsByType[eventType].push(new Date(event.timestamp));
    }

    for (const [eventType, timestamps] of Object.entries(eventsByType)) {
      if (timestamps.length < 2) continue;
      const sorted = timestamps.sort((a, b) => a.getTime() - b.getTime());
      const intervals: number[] = [];
      for (let i = 1; i < sorted.length; i++) {
        const diffDays = (sorted[i].getTime() - sorted[i - 1].getTime()) / (1000 * 60 * 60 * 24);
        if (diffDays > 0.5) {
          // Ignore intervals under 12 hours (likely duplicates)
          intervals.push(diffDays);
        }
      }
      if (intervals.length > 0) {
        eventIntervals[eventType] =
          Math.round((intervals.reduce((a, b) => a + b, 0) / intervals.length) * 10) / 10;
      }
    }
  } catch (err) {
    console.error("Error loading device events for packing hints:", err);
  }

  return {
    avgTdd,
    completeDays,
    doseHistoryFailed,
    timeZoneUnavailableReason,
    eventIntervals,
  };
});
