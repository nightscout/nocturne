import type { CustomReportRunResponse } from "@nocturne/api-client";
import { runCustomReportTemplate } from "#lib/api/generated/customReportTemplateRuns.generated.remote.js";
import type { DateRangeInput } from "#lib/api/report-range.js";
import { readOverReportRange, type Read, type ReportWindow } from "#lib/hooks/report-range-read.js";
import type { ComparedPeriods } from "#lib/components/reports/custom/workspace/open-as-custom.js";

type TemplateRunArguments = Parameters<typeof runCustomReportTemplate>[0];

export interface TemplateRunRequest {
  /** The template's id, as the API names it. */
  template: string;
  /** The viewer's glucose unit; none leaves it to the API. */
  units?: string;
  /** The periods the template's comparisons compare, in place of its own. */
  periods?: ComparedPeriods;
}

const trimmed = (text: string | null | undefined) => text?.trim() || undefined;

/** Whether the page names a range of its own: days, or either end of dates. */
export function namesRange(range: DateRangeInput): boolean {
  return range.days != null || range.from != null || range.to != null;
}

/** The arguments the generated query takes for a run over `window`, or over no range. */
export function templateRunArguments(
  { template, units, periods }: TemplateRunRequest,
  window?: ReportWindow
): TemplateRunArguments {
  const base = { id: template, from: window?.startDate, to: window?.endDate, units };
  if (!periods) return base;
  if ("preset" in periods) return { ...base, preset: periods.preset };
  return {
    ...base,
    aFrom: periods.a.from,
    aTo: periods.a.to,
    aLabel: trimmed(periods.a.label),
    bFrom: periods.b.from,
    bTo: periods.b.to,
    bLabel: trimmed(periods.b.label),
  };
}

/**
 * The template run over the page's patient days, as every report read resolves them. A page that
 * names periods and no range runs no range.
 */
export function readTemplateRun(
  request: TemplateRunRequest,
  range: DateRangeInput
): Read<CustomReportRunResponse> {
  if (request.periods && !namesRange(range)) {
    return runCustomReportTemplate(templateRunArguments(request));
  }
  return readOverReportRange(range, (window) =>
    runCustomReportTemplate(templateRunArguments(request, window))
  );
}
