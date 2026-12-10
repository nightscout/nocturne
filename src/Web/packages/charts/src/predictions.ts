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
  curves: PredictionCurves;
}

/** How forecasts draw: a cone over every curve, every curve as a line, or one curve. */
export type PredictionDisplayMode = "cone" | "lines" | "main" | "iob" | "zt" | "uam" | "cob";
