/**
 * A goal's trajectory as a custom report run. A query, so the page's server render holds the chart;
 * the generated run is a command, which only a browser calls. The spec is built here from the
 * goal's own terms, and the API runs it under the reader's access as any custom report.
 */
import { getRequestEvent, query } from "$app/server";
import { error } from "@sveltejs/kit";
import { z } from "zod";
import { errorStatus } from "#lib/forms/submit-error.js";
import { goalReportFailed } from "#lib/api/remote-messages.svelte.js";
import { rateLimitedError } from "#lib/forms/submit-messages.svelte.js";
import { goalTrajectorySpec } from "#lib/components/goals/goal-trajectory-spec.js";

const requestSchema = z.object({
  goalId: z.uuid(),
  dataset: z.string().min(1).max(64),
  field: z.string().min(1).max(64),
  days: z.number().int().min(1).max(90),
  since: z.number().int().nonnegative(),
});

export const getGoalTrajectory = query(requestSchema, async (request) => {
  const { locals } = getRequestEvent();
  try {
    return await locals.apiClient.customReports.runCustomReport({
      spec: goalTrajectorySpec(request, Date.now()),
    });
  } catch (err) {
    const status = errorStatus(err);
    if (status === 401) locals.answerUnauthorizedQuery();
    if (status === 403) error(403, "Forbidden");
    if (status === 429) error(429, rateLimitedError());
    console.error("Error in goal-trajectory.getGoalTrajectory:", err);
    error(500, goalReportFailed());
  }
});
