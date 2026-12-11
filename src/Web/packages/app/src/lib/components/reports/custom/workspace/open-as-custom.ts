/**
 * The hand-off from a report page to the report builder: a link to the new report page naming one
 * of the API's ready-made reports (`ReportTemplates`) and the page's range, as the reports pages
 * state it (`days`, or `from` and `to`), and for a comparison the two periods it compares
 * (`preset`, or `aFrom`, `aTo`, `bFrom`, `bTo` with their names `aLabel` and `bLabel`, as the
 * comparison page and the template run name them). The new report page opens that report over that
 * range and those periods.
 */

/** The query parameter naming the ready-made report. */
export const TEMPLATE_PARAM = "template";

/** A period of whole local days a comparison compares, both counted, and its name. */
export interface ComparedPeriod {
  /** The first local date, yyyy-MM-dd. */
  from: string;
  /** The last local date, yyyy-MM-dd, counted. */
  to: string;
  label?: string | null;
}

/**
 * The two periods a comparison compares: a preset's (`last14-prior14` and so on), or period A's and
 * period B's.
 */
export type ComparedPeriods = { preset: string } | { a: ComparedPeriod; b: ComparedPeriod };

/** The name the period comparison dataset goes by. */
const PERIOD_COMPARISON = "period_comparison";
/** The parameters a hand-off's periods take. */
const PERIOD_PARAMS = ["preset", "aFrom", "aTo", "aLabel", "bFrom", "bTo", "bLabel"] as const;

/** What a hand-off asks for. */
export interface OpenRequest {
  template: string;
  /** The last this many days; null when the request names dates, or no range. */
  days: number | null;
  /** The first local date, yyyy-MM-dd; null unless `to` is given too. */
  from: string | null;
  /** The last local date, yyyy-MM-dd, counted. */
  to: string | null;
  /** The periods a comparison compares in place of the report's own; null keeps the report's. */
  periods: ComparedPeriods | null;
}

/** A page's range as the reports pages hold it (`useDateParams`). */
export interface PageRange {
  days?: number | null;
  from?: string | null;
  to?: string | null;
}

const DATE = /^\d{4}-\d{2}-\d{2}$/;

/**
 * The query of the new report page that opens `template` over `range` (its dates when it has both,
 * else its days), and for a comparison over `periods`.
 */
export function openAsCustomQuery(
  template: string,
  range: PageRange,
  periods?: ComparedPeriods
): string {
  const query = new URLSearchParams({ [TEMPLATE_PARAM]: template });
  if (range.from && range.to) {
    query.set("from", range.from);
    query.set("to", range.to);
  } else if (range.days) {
    query.set("days", String(range.days));
  }
  if (periods && "preset" in periods) query.set("preset", periods.preset);
  else if (periods) {
    for (const [side, period] of [
      ["a", periods.a],
      ["b", periods.b],
    ] as const) {
      query.set(`${side}From`, period.from);
      query.set(`${side}To`, period.to);
      if (period.label?.trim()) query.set(`${side}Label`, period.label.trim());
    }
  }
  return `?${query.toString()}`;
}

/** The periods a query names: both of its periods when it reads them, else its preset, else none. */
function comparedPeriods(params: Pick<URLSearchParams, "get">): ComparedPeriods | null {
  const period = (side: "a" | "b"): ComparedPeriod | null => {
    const from = params.get(`${side}From`);
    const to = params.get(`${side}To`);
    if (from === null || to === null || !DATE.test(from) || !DATE.test(to) || from > to)
      return null;
    const label = params.get(`${side}Label`)?.trim();
    return label ? { from, to, label } : { from, to };
  };
  const a = period("a");
  const b = period("b");
  if (a && b) return { a, b };
  const preset = params.get("preset");
  return preset && preset !== "custom" ? { preset } : null;
}

/**
 * The hand-off a query asks for, or null when it names no ready-made report. A range it cannot read
 * is left out.
 */
export function openRequest(params: Pick<URLSearchParams, "get">): OpenRequest | null {
  const template = params.get(TEMPLATE_PARAM);
  if (!template) return null;
  const from = params.get("from");
  const to = params.get("to");
  const dates = from !== null && to !== null && DATE.test(from) && DATE.test(to) && from <= to;
  const days = Number(params.get("days"));
  return {
    template,
    days: !dates && Number.isInteger(days) && days > 0 ? days : null,
    from: dates ? from : null,
    to: dates ? to : null,
    periods: comparedPeriods(params),
  };
}

/** The page's path once a hand-off is read: every parameter but its own. */
export function withoutRequest(url: { pathname: string; search: string; hash: string }): string {
  const left = new URLSearchParams(url.search);
  for (const key of [TEMPLATE_PARAM, "days", "from", "to", ...PERIOD_PARAMS]) left.delete(key);
  const search = left.size > 0 ? `?${left.toString()}` : "";
  return url.pathname + search + url.hash;
}

/**
 * A ready-made report's spec over the request's range, its comparisons over the request's periods,
 * as the API's template run puts them. A spec carried to another range or periods takes the
 * report's name as its title, as its own title can name its own ("last 14 days").
 */
export function specOver(template: { name: string; spec: unknown }, request: OpenRequest): unknown {
  const range =
    request.from && request.to
      ? { from: localMidnight(request.from, 0), to: localMidnight(request.to, 1) }
      : request.days
        ? { hours: request.days * 24 }
        : null;
  const spec: unknown = JSON.parse(JSON.stringify(template.spec));
  if ((range === null && request.periods === null) || !isObject(spec)) return spec;
  const panels = Array.isArray(spec.panels)
    ? spec.panels.map((panel: unknown) => compare(panel, request.periods))
    : spec.panels;
  return {
    ...spec,
    title: template.name,
    ...(range ? { range } : {}),
    ...(panels === undefined ? {} : { panels }),
  };
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** A panel that compares periods, comparing `periods` in place of its own; any other panel as it is. */
function compare(panel: unknown, periods: ComparedPeriods | null): unknown {
  if (
    periods === null ||
    !isObject(panel) ||
    !isObject(panel.dataset) ||
    panel.dataset.name !== PERIOD_COMPARISON
  )
    return panel;
  const dataset = { ...panel.dataset };
  delete dataset.preset;
  delete dataset.a;
  delete dataset.b;
  return { ...panel, dataset: { ...dataset, ...periods } };
}

/**
 * The start of the local day `after` days after `date`, with this browser's offset, so its first
 * ten characters are that day.
 */
function localMidnight(date: string, after: number): string {
  const [y, m, d] = date.split("-").map(Number);
  const at = new Date(y, m - 1, d + after);
  const pad = (n: number) => String(Math.abs(n)).padStart(2, "0");
  const offset = -at.getTimezoneOffset();
  const sign = offset < 0 ? "-" : "+";
  return (
    `${at.getFullYear()}-${pad(at.getMonth() + 1)}-${pad(at.getDate())}T00:00:00` +
    `${sign}${pad(Math.trunc(offset / 60))}:${pad(offset % 60)}`
  );
}
