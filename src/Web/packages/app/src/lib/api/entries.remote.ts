import { getRequestEvent, query } from "$app/server";
import { z } from "zod";
import { errorStatus } from "#lib/forms/submit-error.js";

const treatmentIdSchema = z.object({
  treatmentId: z.string(),
});

/**
 * Look up a v4 entry record by treatmentId, trying each entity type
 * sequentially. Returns the matching record or null if not found in any
 * collection.
 */
export const getEntryByTreatmentId = query(
  treatmentIdSchema,
  async ({ treatmentId }) => {
    const { locals } = getRequestEvent();
    const { apiClient } = locals;

    const fetchers = [
      {
        kind: "bolus" as const,
        fetch: () => apiClient.bolus.getById(treatmentId),
      },
      {
        kind: "carbs" as const,
        fetch: () => apiClient.carbIntake.getById(treatmentId),
      },
      {
        kind: "bgCheck" as const,
        fetch: () => apiClient.bGCheck.getById(treatmentId),
      },
      {
        kind: "note" as const,
        fetch: () => apiClient.note.getById(treatmentId),
      },
      {
        kind: "deviceEvent" as const,
        fetch: () => apiClient.deviceEvent.getById(treatmentId),
      },
    ];

    for (const { kind, fetch } of fetchers) {
      try {
        const data = await fetch();
        if (data?.id) return { kind, data };
      } catch (err) {
        if (errorStatus(err) === 401) locals.answerUnauthorizedQuery();
        // A 404 or other error means this type did not match, so try the next one.
      }
    }

    return null;
  }
);
