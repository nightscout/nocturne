import { scaleLinear, scaleLog } from "d3-scale";
import type { ScaleContinuousNumeric } from "d3-scale";

export const SWIM_LANE_HEIGHT = 0.04;

export interface SwimLanePosition {
  top: number;
  bottom: number;
  visible: boolean;
}

export interface SwimLanePositions {
  pumpMode: SwimLanePosition;
  override: SwimLanePosition;
  profile: SwimLanePosition;
  activity: SwimLanePosition;
}

export interface TrackGeometry {
  top: number;
  bottom: number;
  height: number;
  /** Maps domain value → layerchart y-domain via pixelToGlucoseDomain */
  scale: (value: number) => number;
  /** Independent scale for axis rendering (pixel-space) */
  axisScale: ScaleContinuousNumeric<number, number>;
  /** Zero line in layerchart y-domain coordinates */
  zero: number;
}

export interface TrackLayout {
  readonly basal: TrackGeometry | null;
  readonly glucose: TrackGeometry;
  readonly iobCob: TrackGeometry | null;
  /**
   * False when the lane holds only markers: the server sent an empty IOB range and an empty COB
   * range, so no series is scaled.
   */
  readonly iobCobRanged: boolean;
  /** The server sent a non-empty IOB range, so the IOB series is drawn. */
  readonly iobRanged: boolean;
  /** The server sent a non-empty COB range, so the COB series is drawn. */
  readonly cobRanged: boolean;
  readonly swimLanes: SwimLanePositions;
  readonly ratios: {
    basal: number;
    glucose: number;
    iob: number;
    swimLanes: number;
  };
  /** Reverse mapping from pixel y to glucose domain value */
  readonly pixelToGlucoseDomain: (pixelY: number) => number;
}

export interface TrackVisibility {
  basal?: boolean;
  iob?: boolean;
  cob?: boolean;
}

export interface SwimLaneData {
  pumpMode: boolean;
  override: boolean;
  profile: boolean;
  activity: boolean;
}

/** The share of a lane's sent range added above its maximum, for headroom. */
export const AXIS_HEADROOM = 0.1;

/**
 * The upper end of a lane's axis: the maximum the server sent, plus headroom over the range. Null
 * when the range is empty (`max <= min`), which is a lane with nothing to scale.
 */
export function paddedAxisMax(min: number, max: number): number | null {
  if (!(max > min)) return null;
  return max + (max - min) * AXIS_HEADROOM;
}

/** The carb ratio the IOB/COB lane divides COB by to put it on the insulin axis. */
export const COB_AXIS_CARB_RATIO = 15;

export function computeTrackLayout(
  chartHeight: number,
  glucoseYMax: number,
  maxBasalRate: number | undefined,
  maxIOB: number | undefined,
  visibility: TrackVisibility,
  swimLaneData: SwimLaneData,
  minIOB: number | undefined,
  hasMarkers = false,
  maxCob: number | undefined = undefined,
  carbRatio: number = COB_AXIS_CARB_RATIO
): TrackLayout {
  const showBasalTrack = visibility.basal ?? false;
  const showIobTrack = (visibility.iob ?? false) || (visibility.cob ?? false);
  const basalLimit =
    showBasalTrack && maxBasalRate !== undefined ? paddedAxisMax(0, maxBasalRate) : null;
  const cobMax = maxCob !== undefined && maxCob > 0 ? maxCob / carbRatio : 0;
  const iobRange =
    showIobTrack && maxIOB !== undefined && minIOB !== undefined
      ? { min: minIOB, max: paddedAxisMax(minIOB, Math.max(maxIOB, cobMax)) }
      : null;
  const iobLimits =
    iobRange !== null && iobRange.max !== null ? { min: iobRange.min, max: iobRange.max } : null;
  const iobRanged =
    iobLimits !== null && maxIOB !== undefined && minIOB !== undefined && maxIOB > minIOB;
  const cobRanged = iobLimits !== null && cobMax > iobLimits.min;
  const basalEmpty = maxBasalRate !== undefined && basalLimit === null;
  const iobEmpty = iobRange !== null && iobRange.max === null && !hasMarkers;
  const iobMarkersOnly = iobRange !== null && iobLimits === null && hasMarkers;

  const visibleSwimLaneCount = Object.values(swimLaneData).filter(Boolean).length;
  const swimLanesRatio = visibleSwimLaneCount * SWIM_LANE_HEIGHT;
  const basalRatio = showBasalTrack && !basalEmpty ? 0.12 : 0;
  const iobRatio = showIobTrack && !iobEmpty ? 0.18 : 0;
  const glucoseRatio = 1 - basalRatio - iobRatio - swimLanesRatio;

  const basalTrackHeight = chartHeight * basalRatio;
  const glucoseTrackHeight = chartHeight * glucoseRatio;
  const iobTrackHeight = chartHeight * iobRatio;

  const basalTrackTop = 0;
  const basalTrackBottom = basalTrackHeight;

  const swimLanes = computeSwimLanePositions(chartHeight, basalTrackBottom, swimLaneData);
  const swimLanesBottom = basalTrackBottom + swimLanesRatio * chartHeight;

  const glucoseTrackTop = swimLanesBottom;
  const glucoseTrackBottom = glucoseTrackTop + glucoseTrackHeight;
  const iobTrackTop = glucoseTrackBottom;
  const iobTrackBottom = iobTrackTop + iobTrackHeight;

  const pixelToGlucoseDomain = (pixelY: number) => glucoseYMax * (1 - pixelY / chartHeight);

  const basal: TrackGeometry | null =
    basalLimit !== null
      ? {
          top: basalTrackTop,
          bottom: basalTrackBottom,
          height: basalTrackHeight,
          scale: (rate: number) => {
            const pixelY = basalTrackTop + Math.min(rate / basalLimit, 1) * basalTrackHeight;
            return pixelToGlucoseDomain(pixelY);
          },
          axisScale: scaleLinear().domain([0, basalLimit]).range([basalTrackTop, basalTrackBottom]),
          zero: pixelToGlucoseDomain(basalTrackTop),
        }
      : null;

  const glucose: TrackGeometry = {
    top: glucoseTrackTop,
    bottom: glucoseTrackBottom,
    height: glucoseTrackHeight,
    scale: scaleLinear()
      .domain([0, glucoseYMax])
      .range([pixelToGlucoseDomain(glucoseTrackBottom), pixelToGlucoseDomain(glucoseTrackTop)]),
    axisScale: scaleLinear().domain([0, glucoseYMax]).range([glucoseTrackBottom, glucoseTrackTop]),
    zero: pixelToGlucoseDomain(glucoseTrackBottom),
  };

  const iobCob: TrackGeometry | null = iobMarkersOnly
    ? {
        top: iobTrackTop,
        bottom: iobTrackBottom,
        height: iobTrackHeight,
        scale: () => pixelToGlucoseDomain(iobTrackBottom),
        axisScale: scaleLinear().domain([0, 1]).range([iobTrackBottom, iobTrackTop]),
        zero: pixelToGlucoseDomain(iobTrackBottom),
      }
    : iobLimits
      ? (() => {
          const { min, max } = iobLimits;
          const scale = (value: number) =>
            pixelToGlucoseDomain(iobTrackBottom - ((value - min) / (max - min)) * iobTrackHeight);
          return {
            top: iobTrackTop,
            bottom: iobTrackBottom,
            height: iobTrackHeight,
            scale,
            axisScale: scaleLinear().domain([min, max]).range([iobTrackBottom, iobTrackTop]),
            zero: scale(0),
          };
        })()
      : null;

  return {
    basal,
    glucose,
    iobCob,
    iobCobRanged: iobLimits !== null,
    iobRanged,
    cobRanged,
    swimLanes,
    ratios: { basal: basalRatio, glucose: glucoseRatio, iob: iobRatio, swimLanes: swimLanesRatio },
    pixelToGlucoseDomain,
  };
}

function computeSwimLanePositions(
  contextHeight: number,
  basalTrackBottom: number,
  swimLaneData: SwimLaneData
): SwimLanePositions {
  const swimLaneHeight = contextHeight * SWIM_LANE_HEIGHT;
  let currentY = basalTrackBottom;

  const positions: SwimLanePositions = {
    pumpMode: { top: 0, bottom: 0, visible: false },
    override: { top: 0, bottom: 0, visible: false },
    profile: { top: 0, bottom: 0, visible: false },
    activity: { top: 0, bottom: 0, visible: false },
  };

  const laneOrder = ["pumpMode", "override", "profile", "activity"] as const;
  for (const lane of laneOrder) {
    const visible = swimLaneData[lane];
    positions[lane] = {
      top: currentY,
      bottom: visible ? currentY + swimLaneHeight : currentY,
      visible,
    };
    if (visible) currentY += swimLaneHeight;
  }

  return positions;
}

/** Nightscout's focus-chart log domain, in mg/dL (lib/client/chart.js). */
export const NIGHTSCOUT_GLUCOSE_DOMAIN: readonly [number, number] = [30, 510];

/**
 * cgm-remote-monitor's focus chart: glucose on a log scale over the whole plot, and basal drawn
 * down from the top edge over its first quarter (domain `[0, max * 1.1]`), with no IOB/COB track or
 * swim lanes. `glucose.axisScale` is a log scale here, so callers that read it as linear (the
 * default glucose axis and gradient stops) must not be drawn in this layout.
 */
export function computeNightscoutTrackLayout(
  chartHeight: number,
  glucoseYMax: number,
  maxBasalRate: number | undefined
): TrackLayout {
  const pixelToGlucoseDomain = (pixelY: number) => glucoseYMax * (1 - pixelY / chartHeight);

  const [lo, hi] = NIGHTSCOUT_GLUCOSE_DOMAIN;
  const logAxis = scaleLog().domain([lo, hi]).range([chartHeight, 0]).clamp(true);
  const glucose: TrackGeometry = {
    top: 0,
    bottom: chartHeight,
    height: chartHeight,
    scale: (value: number) => pixelToGlucoseDomain(logAxis(Math.max(value, lo))),
    axisScale: logAxis,
    zero: pixelToGlucoseDomain(chartHeight),
  };

  const basalHeight = chartHeight / 4;
  const basal: TrackGeometry | null =
    maxBasalRate === undefined
      ? null
      : (() => {
          const basalMax = paddedAxisMax(0, maxBasalRate);
          if (basalMax === null) return null;
          return {
            top: 0,
            bottom: basalHeight,
            height: basalHeight,
            scale: (rate: number) =>
              pixelToGlucoseDomain(Math.min(rate / basalMax, 1) * basalHeight),
            axisScale: scaleLinear().domain([0, basalMax]).range([0, basalHeight]),
            zero: pixelToGlucoseDomain(0),
          };
        })();

  const hidden: SwimLanePosition = { top: 0, bottom: 0, visible: false };
  return {
    basal,
    glucose,
    iobCob: null,
    iobCobRanged: false,
    iobRanged: false,
    cobRanged: false,
    swimLanes: { pumpMode: hidden, override: hidden, profile: hidden, activity: hidden },
    ratios: { basal: 0.25, glucose: 1, iob: 0, swimLanes: 0 },
    pixelToGlucoseDomain,
  };
}
