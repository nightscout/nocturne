/**
 * The hand-off from a report page to the report builder: a link to the new report page naming one of the API's
 * ready-made reports (`ReportTemplates`) and the page's range, as the reports pages state it (`days`, or `from` and
 * `to`). The new report page opens that report over that range.
 */

/** The query parameter naming the ready-made report. */
export const TEMPLATE_PARAM = "template";

/** What a hand-off asks for. */
export interface OpenRequest {
  template: string;
  /** The last this many days; null when the request names dates, or no range. */
  days: number | null;
  /** The first local date, yyyy-MM-dd; null unless `to` is given too. */
  from: string | null;
  /** The last local date, yyyy-MM-dd, counted. */
  to: string | null;
}

/** A page's range as the reports pages hold it (`useDateParams`). */
export interface PageRange {
  days?: number | null;
  from?: string | null;
  to?: string | null;
}

const DATE = /^\d{4}-\d{2}-\d{2}$/;

/** The query of the new report page that opens `template` over `range`: its dates when it has both, else its days. */
export function openAsCustomQuery(template: string, range: PageRange): string {
  const query = new URLSearchParams({ [TEMPLATE_PARAM]: template });
  if (range.from && range.to) {
    query.set("from", range.from);
    query.set("to", range.to);
  } else if (range.days) {
    query.set("days", String(range.days));
  }
  return `?${query.toString()}`;
}

/** The hand-off a query asks for, or null when it names no ready-made report. A range it cannot read is left out. */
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
  };
}

/** The page's path once a hand-off is read: every parameter but its own. */
export function withoutRequest(url: { pathname: string; search: string; hash: string }): string {
  const left = new URLSearchParams(url.search);
  for (const key of [TEMPLATE_PARAM, "days", "from", "to"]) left.delete(key);
  const search = left.size > 0 ? `?${left.toString()}` : "";
  return url.pathname + search + url.hash;
}

/**
 * A ready-made report's spec over the request's range. A spec carried to another range takes the report's name as
 * its title, as its own title can name its own range ("last 14 days").
 */
export function specOver(template: { name: string; spec: unknown }, request: OpenRequest): unknown {
  const range =
    request.from && request.to
      ? { from: localMidnight(request.from, 0), to: localMidnight(request.to, 1) }
      : request.days
        ? { hours: request.days * 24 }
        : null;
  const spec: unknown = JSON.parse(JSON.stringify(template.spec));
  if (range === null || typeof spec !== "object" || spec === null || Array.isArray(spec)) return spec;
  return { ...spec, title: template.name, range };
}

/** The start of the local day `after` days after `date`, with this browser's offset, so its first ten characters are that day. */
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
