import { PredictionDisplayMode } from "./enums.js";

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

const EVERY_CURVE = ["main", "iobOnly", "zeroTemp", "uam", "cob"] as const;

const CURVES_DRAWN: Record<PredictionDisplayMode, readonly (keyof PredictionCurves)[]> = {
  [PredictionDisplayMode.Cone]: EVERY_CURVE,
  [PredictionDisplayMode.Lines]: EVERY_CURVE,
  [PredictionDisplayMode.Main]: ["main"],
  [PredictionDisplayMode.Iob]: ["iobOnly"],
  [PredictionDisplayMode.Zt]: ["zeroTemp"],
  [PredictionDisplayMode.Uam]: ["uam"],
  [PredictionDisplayMode.Cob]: ["cob"],
};

/** The curves a display mode draws, the main one first; the cone spans every curve. */
export function drawnCurves(
  curves: PredictionCurves,
  displayMode: PredictionDisplayMode
): PredictionPoint[][] {
  return CURVES_DRAWN[displayMode].map((name) => curves[name]);
}
