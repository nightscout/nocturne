import { getReportRange } from "#lib/api/reports.remote.js";
import type { DocumentAnswers } from "#lib/reports/document-answers.svelte.js";
import { isRefusal } from "#lib/forms/submit-error.js";
import type { DateRangeInput } from "./date-params.svelte";

/** The instants a report's patient days span, as {@link getReportRange} resolves them. */
export interface ReportWindow {
  startDate: string;
  endDate: string;
}

/** The part of a remote query a report reads: what `contextResource` takes. */
export interface Read<T> {
  readonly loading: boolean;
  readonly error: unknown;
  readonly current: T | undefined;
  refresh: () => unknown;
}

/** The window a report's figures cover, and when the page last read them. */
export interface ReportDateRange {
  from: string;
  to: string;
  lastUpdated: string;
}

/**
 * `read` over the window `input` resolves to in the patient's zone, with that window as
 * `dateRange`. The page holds the generated queries `read` makes, so a command that names them in
 * its `Invalidates` refreshes the report. Call where `contextResource` builds its query: the range
 * is read first, and the figures once it has resolved. `sent` is where the range comes from when
 * the document brings it.
 */
export function readOverReportRange<T extends object>(
  input: DateRangeInput | undefined,
  read: (window: ReportWindow) => Read<T>,
  { defaultDays, sent }: { defaultDays?: number; sent?: DocumentAnswers } = {}
): Read<T & { dateRange: ReportDateRange }> {
  const readRange = sent?.over("getReportRange", getReportRange) ?? getReportRange;
  const range = readRange({ ...input, defaultDays });
  if (!range.current) {
    return {
      loading: range.loading,
      error: range.error,
      current: undefined,
      refresh: () => range.refresh(),
    };
  }

  // Only the instants: the rest of the range would make the figures a different query from the one
  // the document brings.
  const { startDate, endDate } = range.current;
  const window = { startDate, endDate };
  const figures = read(window);
  const current = figures.current;
  return {
    loading: figures.loading,
    error: figures.error,
    current: current && {
      ...current,
      dateRange: {
        from: window.startDate,
        to: window.endDate,
        lastUpdated: new Date().toISOString(),
      },
    },
    refresh: () => figures.refresh(),
  };
}

/**
 * Several reads as one: loading while any loads, the first error, and `combine`'s value only once
 * every read has one. A refresh refreshes them all.
 */
export function allOf<T>(reads: readonly Read<unknown>[], combine: () => T): Read<T> {
  return {
    loading: reads.some((read) => read.loading),
    error: reads.find((read) => read.error)?.error,
    current: reads.every((read) => read.current !== undefined) ? combine() : undefined,
    refresh: () => Promise.all(reads.map((read) => read.refresh())),
  };
}

/**
 * `read`, with a refusal (401 or 403) read as `fallback`: a figure the viewer's scopes do not allow
 * leaves its part of the report empty rather than failing the report.
 */
export function refusedAs<T>(read: Read<T>, fallback: T): Read<T> {
  const refused = isRefusal(read.error);
  return {
    loading: read.loading,
    error: refused ? undefined : read.error,
    current: refused ? fallback : read.current,
    refresh: () => read.refresh(),
  };
}
