/**
 * The reports the app ships today, in the order and grouping of its reports page
 * (src/Web/packages/app/src/lib/navigation/report-navigation.svelte.ts). Only reports marked
 * available there belong here; the marketing pages quote this list and its length, so it must not
 * run ahead of the product.
 */
export type ReportPreview =
  | "summary"
  | "agp"
  | "distribution"
  | "quality"
  | "year"
  | "readings"
  | "day"
  | "week"
  | "comparison"
  | "steps"
  | "heart"
  | "sleep"
  | "treatments"
  | "basal"
  | "insulin"
  | "loop"
  | "site"
  | "idp"
  | "battery";

export interface Report {
  name: string;
  /** Sidebar label, as the app abbreviates it. */
  short: string;
  group: "The big picture" | "Patterns & trends" | "Lifestyle impact" | "Treatment insights";
  preview: ReportPreview;
}

export const REPORTS: readonly Report[] = [
  { name: "Executive summary", short: "Summary", group: "The big picture", preview: "summary" },
  { name: "Glucose profile (AGP)", short: "AGP", group: "The big picture", preview: "agp" },
  {
    name: "Glucose distribution",
    short: "Distribution",
    group: "The big picture",
    preview: "distribution",
  },
  { name: "Data quality", short: "Data quality", group: "The big picture", preview: "quality" },
  { name: "Year overview", short: "Year overview", group: "Patterns & trends", preview: "year" },
  { name: "Day-by-day view", short: "Readings", group: "Patterns & trends", preview: "readings" },
  { name: "Day in review", short: "Day in review", group: "Patterns & trends", preview: "day" },
  { name: "Week to week", short: "Week to week", group: "Patterns & trends", preview: "week" },
  { name: "Comparison", short: "Comparison", group: "Patterns & trends", preview: "comparison" },
  { name: "Step count", short: "Steps", group: "Lifestyle impact", preview: "steps" },
  { name: "Heart rate", short: "Heart rate", group: "Lifestyle impact", preview: "heart" },
  { name: "Sleep & overnight", short: "Sleep", group: "Lifestyle impact", preview: "sleep" },
  {
    name: "Treatment log",
    short: "Treatments",
    group: "Treatment insights",
    preview: "treatments",
  },
  {
    name: "Basal rate analysis",
    short: "Basal analysis",
    group: "Treatment insights",
    preview: "basal",
  },
  {
    name: "Insulin delivery",
    short: "Insulin delivery",
    group: "Treatment insights",
    preview: "insulin",
  },
  { name: "Loop analysis", short: "Loop analysis", group: "Treatment insights", preview: "loop" },
  {
    name: "Site change impact",
    short: "Site changes",
    group: "Treatment insights",
    preview: "site",
  },
  { name: "Insulin dosing profile", short: "IDP", group: "Treatment insights", preview: "idp" },
  { name: "Battery", short: "Battery", group: "Treatment insights", preview: "battery" },
] as const;

export const AVAILABLE_REPORT_COUNT = REPORTS.length;
