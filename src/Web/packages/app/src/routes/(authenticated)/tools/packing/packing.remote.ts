/**
 * Remote function for the packing calculator tool.
 *
 * Fetches the average TDD and the average change intervals server-side
 */
import { getRequestEvent, query } from "$app/server";
import type { DeviceRenewalInterval, TimeZoneUnavailableReason } from "#lib/api/index.js";
import { getDailyBasalBolusReport } from "#lib/api/reports.remote.js";

/** The days before today that the dose average looks at. */
const DOSE_HISTORY_DAYS = 14;

/** The days up to now that the change intervals look at. */
const CHANGE_HISTORY_DAYS = 90;

/**
 * Get packing hints: the average TDD of the complete days in the 14 days before today, and the
 * average days between changes over the last 90 days. `avgTdd` is null when no day is complete, when the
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

  const historyStart = new Date(now);
  historyStart.setDate(historyStart.getDate() - CHANGE_HISTORY_DAYS);
  let renewalIntervals: DeviceRenewalInterval[] = [];

  try {
    renewalIntervals = await apiClient.deviceEvent.getRenewalIntervals(
      historyStart.toISOString(),
      now.toISOString()
    );
  } catch (err) {
    console.error("Error loading change intervals for packing hints:", err);
  }

  return {
    avgTdd,
    completeDays,
    doseHistoryFailed,
    timeZoneUnavailableReason,
    renewalIntervals,
  };
});
