/**
 * One of the API's own report templates run over a report page's range, so the page draws its chart from the same
 * spec its "Open as custom report" hands to the builder. The range is the page's patient days, resolved as every
 * report query resolves them, and the glucose unit is the viewer's. A share or guest may run it: the template is the
 * server's, not a spec of their own.
 */
import { getRequestEvent, query } from "$app/server";
import { error } from "@sveltejs/kit";
import { z } from "zod";
import { DateRangeSchema, resolveReportRange } from "#lib/api/report-range.js";

const requestSchema = DateRangeSchema.extend({
  template: z.string().min(1).max(64),
  units: z.enum(["mg/dl", "mmol"]).optional(),
});

export const getTemplateRun = query(requestSchema, async ({ template, units, ...range }) => {
  const { locals } = getRequestEvent();
  const { startDate, endDate } = await resolveReportRange(range);
  try {
    return await locals.apiClient.customReportTemplates.runCustomReportTemplate(template, undefined, startDate, endDate, units);
  } catch (err) {
    const status = typeof err === "object" && err !== null && "status" in err ? err.status : undefined;
    if (status === 401) error(401, "Unauthorized");
    if (status === 403) error(403, "Forbidden");
    if (status === 404) error(404, "No such report");
    if (status === 429) error(429, "Too many requests");
    console.error("Error in report-template-run.getTemplateRun:", err);
    error(500, "Failed to run the report");
  }
});
