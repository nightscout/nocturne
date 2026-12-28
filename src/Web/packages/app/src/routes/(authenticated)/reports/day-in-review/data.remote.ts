/**
 * Remote functions for day-in-review report Fetches sensor glucose, boluses, and carb intakes for a
 * specific day
 */
import { z } from "zod";
import { getRequestEvent, query } from "$app/server";
import { error } from "@sveltejs/kit";
import { getAll as getApsSnapshots } from "#lib/api/generated/apsSnapshots.generated.remote.js";
import { getInsulinDeliveryStatistics } from "#lib/api/generated/statistics.generated.remote.js";
import { readable } from "#lib/server/patient-timezone.js";
import { getPatientTimeZone } from "#lib/api/report-range.js";
import { invalidDate } from "#lib/api/remote-messages.svelte.js";
import { getLocalDayBoundariesUtc } from "#lib/utils/timezone.js";

/** Get day-in-review data for a specific date */
export const getDayInReviewData = query(
  z.string(), // date string in ISO format (YYYY-MM-DD)
  async (dateParam) => {
    if (!dateParam) {
      throw error(400, invalidDate());
    }

    const date = new Date(dateParam);
    if (isNaN(date.getTime())) {
      throw error(400, invalidDate());
    }

    const { locals } = getRequestEvent();
    const { apiClient } = locals;

    // Resolve the patient's timezone so the day boundaries are their day, not the server's
    const timezone = await getPatientTimeZone();
    const { start, end } = getLocalDayBoundariesUtc(dateParam, timezone);
    const dayStart = start.toISOString();
    const dayEnd = end.toISOString();

    // Fetch v4 data, APS snapshots for historical predictions, and insulin delivery stats
    // (scheduled vs additional basal breakdown), none of which depends on another
    const [
      entriesResponse,
      bolusResponse,
      carbResponse,
      noteResponse,
      apsResponse,
      insulinDelivery,
    ] = await Promise.all([
      apiClient.sensorGlucose.getAll(dayStart, dayEnd, 10000),
      apiClient.bolus.getAll(dayStart, dayEnd, 1000),
      apiClient.carbIntake.getAll(dayStart, dayEnd, 1000),
      apiClient.note.getAll(dayStart, dayEnd, 1000),
      readable(() =>
        getApsSnapshots({ from: dayStart, to: dayEnd, limit: 1000, sort: "timestamp_asc" })
      ),
      getInsulinDeliveryStatistics({
        startDate: dayStart,
        endDate: dayEnd,
        includeBoluses: true,
      }),
    ]);

    const entries = entriesResponse.data ?? [];
    const boluses = bolusResponse.data ?? [];
    const carbIntakes = carbResponse.data ?? [];
    const notes = noteResponse.data ?? [];
    const apsSnapshots = apsResponse?.data ?? [];

    // Calculate analysis from the backend - this includes treatmentSummary
    const analysis =
      entries.length > 0
        ? await apiClient.statistics.analyzeGlucoseDataExtended({
            entries,
            boluses,
            carbIntakes,
            startDate: dayStart,
            endDate: dayEnd,
          })
        : null;

    // Use the treatmentSummary from analysis (if available) to avoid redundant API call
    // The backend AnalyzeGlucoseDataExtended already calculates TreatmentSummary
    // If no entries but we have boluses/carbIntakes, calculate treatmentSummary directly
    const treatmentSummary =
      analysis?.treatmentSummary ??
      (boluses.length > 0 || carbIntakes.length > 0
        ? await apiClient.statistics.calculateTreatmentSummary({ boluses, carbIntakes })
        : null);

    return {
      date: dateParam,
      entries,
      boluses,
      carbIntakes,
      notes,
      analysis,
      treatmentSummary,
      insulinDelivery,
      apsSnapshots,
      /** The zone the day's boundaries were taken in; UTC when the patient has none, as they were. */
      timeZone: timezone ?? "UTC",
      dateRange: {
        from: dayStart,
        to: dayEnd,
      },
    };
  }
);
