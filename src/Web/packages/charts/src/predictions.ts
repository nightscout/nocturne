import { PredictionDisplayMode } from "./enums.js";
import type { PredictionOptions } from "./options.js";

/** Prediction point with timestamp for charting */
export interface PredictionPoint {
  timestamp: number;
  value: number;
}

/** Prediction curves with timestamps for visualization */
export interface PredictionCurves {
  /** Main prediction curve */
  main: PredictionPoint[];
  /** IOB-only prediction */
  iobOnly: PredictionPoint[];
  /** UAM prediction */
  uam: PredictionPoint[];
  /** COB prediction */
  cob: PredictionPoint[];
  /** Zero-temp prediction */
  zeroTemp: PredictionPoint[];
}

/** Transformed prediction response for the frontend */
export interface PredictionData {
  timestamp: Date;
  /** Null where the reader cannot see the value, or the source has none. */
  currentBg: number | null;
  delta: number | null;
  eventualBg: number | null;
  iob: number | null;
  cob: number | null;
  sensitivityRatio: number | null;
  intervalMinutes: number;
  /** The forecast starts from a reading past the sensor's range. */
  isEstimate?: boolean;
  curves: PredictionCurves;
}

const EVERY_CURVE = ["main", "iobOnly", "zeroTemp", "uam", "cob"] as const;

const CURVES_DRAWN: Record<
  Exclude<PredictionDisplayMode, typeof PredictionDisplayMode.Cone>,
  readonly (keyof PredictionCurves)[]
> = {
  [PredictionDisplayMode.Lines]: EVERY_CURVE,
  [PredictionDisplayMode.Main]: ["main"],
  [PredictionDisplayMode.Iob]: ["iobOnly"],
  [PredictionDisplayMode.Zt]: ["zeroTemp"],
  [PredictionDisplayMode.Uam]: ["uam"],
  [PredictionDisplayMode.Cob]: ["cob"],
};

/** A point of a forecast line, shaped as the glucose line's own points are but for `isForecast`. */
export interface ForecastLinePoint {
  time: Date;
  sgv: number;
  isForecast: true;
}

/** The spread of the forecast curves at one time. */
export interface ForecastConePoint {
  time: Date;
  min: number;
  max: number;
}

/**
 * The cone drawn around a forecast up to `until` (Unix milliseconds). It follows the first curve
 * that has points and ends where that one does, so the rest of a longer curve is in no cone.
 */
export function forecastCone(curves: PredictionCurves, until = Infinity): ForecastConePoint[] {
  const present = EVERY_CURVE.map((name) => curves[name]).filter((curve) => curve.length > 0);
  if (present.length === 0) return [];
  return present[0]
    .filter((point) => point.timestamp <= until)
    .map((point, i) => {
      const values = present.map((curve) => curve[i]?.value ?? point.value);
      return {
        time: new Date(point.timestamp),
        min: Math.min(...values),
        max: Math.max(...values),
      };
    });
}

/**
 * The lines a display mode draws of a forecast up to `until` (Unix milliseconds), the main curve
 * first. The cone's is its upper side.
 */
export function drawnForecast(
  curves: PredictionCurves,
  displayMode: PredictionDisplayMode,
  until = Infinity
): ForecastLinePoint[][] {
  if (displayMode === PredictionDisplayMode.Cone) {
    return [
      forecastCone(curves, until).map(({ time, max }) => ({ time, sgv: max, isForecast: true })),
    ];
  }
  return CURVES_DRAWN[displayMode].map((name) =>
    curves[name]
      .filter((point) => point.timestamp <= until)
      .map((point) => ({
        time: new Date(point.timestamp),
        sgv: point.value,
        isForecast: true,
      }))
  );
}

/**
 * The forecast a chart draws, in `displayMode`: null when the options do not ask for one (shown and
 * enabled) or there is no prediction data. The one place that decides whether a forecast exists,
 * for the plot and the overview strip alike.
 */
export function forecastFor(
  options: PredictionOptions | undefined,
  data: PredictionData | null,
  displayMode: PredictionDisplayMode,
  until = Infinity
): ForecastLinePoint[][] | null {
  return options?.show && options.enabled && data
    ? drawnForecast(data.curves, displayMode, until)
    : null;
}
