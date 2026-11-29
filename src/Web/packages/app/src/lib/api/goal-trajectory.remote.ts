/**
 * A goal's trajectory as a custom report run. A query, so the page's server render holds the chart; the generated
 * run is a command, which only a browser calls. The spec is built here from the goal's own terms, and the API runs it
 * under the reader's access as any custom report.
 */
import { getRequestEvent, query } from "$app/server";
import { error } from "@sveltejs/kit";
import { z } from "zod";
import { goalTrajectorySpec } from "#lib/components/goals/goal-trajectory-spec.js";

const requestSchema = z.object({
  goalId: z.uuid(),
  dataset: z.string().min(1).max(64),
  field: z.string().min(1).max(64),
  days: z.number().int().min(1).max(90),
  since: z.number().int().nonnegative(),
  dueOn: z.number().int().nonnegative().optional(),
});

export const getGoalTrajectory = query(requestSchema, async (request) => {
  const { locals } = getRequestEvent();
  try {
    return await locals.apiClient.customReports.runCustomReport({ spec: goalTrajectorySpec(request, Date.now()) });
  } catch (err) {
    const status = typeof err === "object" && err !== null && "status" in err ? err.status : undefined;
    if (status === 401) error(401, "Unauthorized");
    if (status === 403) error(403, "Forbidden");
    if (status === 429) error(429, "Too many requests");
    console.error("Error in goal-trajectory.getGoalTrajectory:", err);
    error(500, "Failed to run the goal's report");
  }
});
