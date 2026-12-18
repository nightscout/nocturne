import type { ChartColorMode, PredictionDisplayMode } from "@nocturne/api-client";

/**
 * The chart values a preference holds before the viewer or the API has said otherwise. A preference
 * reads them before any query can answer, so each is declared once here and held equal to the
 * server's `ClockChartConfig` default by `ChartDefaultsMirrorTests`.
 */

export const DEFAULT_PREDICTION_MINUTES = 30;

export const DEFAULT_PREDICTION_DISPLAY_MODE: `${PredictionDisplayMode}` = "cone";

export const DEFAULT_CHART_COLOR_MODE: `${ChartColorMode}` = "continuous";

export const DEFAULT_CHART_LINE_COLOR = "#22c55e";
