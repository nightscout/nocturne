/**
 * One of the API's own report templates run over a report page's range, so the page draws its chart
 * from the same spec its "Open as custom report" hands to the builder. The range is the page's
 * patient days, resolved as every report query resolves them, and the glucose unit is the viewer's.
 * A template that compares two periods compares the page's, when it names them, in place of its
 * own; a page that names periods and no range runs no range. A share or guest may run it: the
 * template is the server's, not a spec of their own.
 */
import { getRequestEvent, query } from "$app/server";
import { error } from "@sveltejs/kit";
import { GlucoseUnitsPreference } from "@nocturne/api-client";
import { z } from "zod";
import { errorStatus } from "#lib/forms/submit-error.js";
import { DateRangeSchema, resolveReportRange } from "#lib/api/report-range.js";

const day = z.string().regex(/^\d{4}-\d{2}-\d{2}$/);
const period = z.object({ from: day, to: day, label: z.string().max(200).nullish() });

const requestSchema = DateRangeSchema.extend({
  template: z.string().min(1).max(64),
  units: z.enum(GlucoseUnitsPreference).optional(),
  /** The periods the template's comparisons compare: a preset's, or period A's and period B's. */
  periods: z
    .union([z.object({ preset: z.string().min(1).max(64) }), z.object({ a: period, b: period })])
    .optional(),
});

export const getTemplateRun = query(
  requestSchema,
  async ({ template, units, periods, ...range }) => {
    const { locals } = getRequestEvent();
    const ranged = !periods || range.days != null || range.from != null || range.to != null;
    const { startDate, endDate } = ranged
      ? await resolveReportRange(range)
      : { startDate: undefined, endDate: undefined };
    const label = (text: string | null | undefined) => text?.trim() || undefined;
    try {
      const client = locals.apiClient.customReportTemplates;
      if (!periods)
        return await client.runCustomReportTemplate(template, undefined, startDate, endDate, units);
      return "preset" in periods
        ? await client.runCustomReportTemplate(
            template,
            undefined,
            startDate,
            endDate,
            units,
            periods.preset
          )
        : await client.runCustomReportTemplate(
            template,
            undefined,
            startDate,
            endDate,
            units,
            undefined,
            periods.a.from,
            periods.a.to,
            label(periods.a.label),
            periods.b.from,
            periods.b.to,
            label(periods.b.label)
          );
    } catch (err) {
      const status = errorStatus(err);
      if (status === 401) locals.answerUnauthorizedQuery();
      if (status === 403) error(403, "Forbidden");
      if (status === 404) error(404, "No such report");
      if (status === 429) error(429, "Too many requests");
      console.error("Error in report-template-run.getTemplateRun:", err);
      error(500, "Failed to run the report");
    }
  }
);
