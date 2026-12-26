import type { BasalPointDto } from "../dto.js";
import { BasalDeliveryOrigin } from "../enums.js";

/**
 * Whether a basal point departs from the schedule, which the chart paints in the temp-basal colour
 * and labels "Auto Basal" / "Temp Basal".
 *
 * A null `scheduledRate` means no schedule covers that time. That is an absence of knowledge, not a
 * deviation, so it must not read as one: the tooltip would otherwise assert a departure from a
 * schedule nobody knows, alongside a blank "Scheduled" row.
 */
export function isBasalAdjusted(
  origin: BasalDeliveryOrigin | undefined,
  rate: number | undefined,
  scheduledRate: number | null | undefined
): boolean {
  const canBeAdjusted =
    origin === BasalDeliveryOrigin.Algorithm ||
    origin === BasalDeliveryOrigin.Manual ||
    origin === BasalDeliveryOrigin.ExtendedBolus;

  return canBeAdjusted && scheduledRate != null && rate !== scheduledRate;
}

/**
 * The rate and origin to draw a basal point with. Where a bolus counts the insulin of an extended
 * bolus, the API's own are the schedule's, and the area still shows what the pump gave.
 */
export function drawnDelivery(
  point: Pick<BasalPointDto, "rate" | "origin" | "pumpRate" | "countedByBolus">
): Pick<BasalPointDto, "rate" | "origin"> {
  return {
    rate: point.pumpRate ?? point.rate,
    origin: point.countedByBolus ? BasalDeliveryOrigin.ExtendedBolus : point.origin,
  };
}

/** One colour of a delivered rate, U/h, from the rate it starts at to the rate it ends at. */
export interface BasalLayer {
  from: number;
  to: number;
  fillColor: string;
}

/**
 * How a basal point is drawn: its whole rate in its own colour, or under an extended bolus the
 * schedule in the basal colour with the bolus on top.
 */
export function basalLayers(point: {
  rate?: number | null;
  scheduledRate?: number | null;
  extendedBolusRate?: number | null;
  fillColor: string;
}): BasalLayer[] {
  if (!point.rate) return [];
  const { rate, fillColor } = point;
  if (point.extendedBolusRate == null || point.scheduledRate == null)
    return [{ from: 0, to: rate, fillColor }];
  return [
    { from: 0, to: point.scheduledRate, fillColor: "var(--insulin-basal)" },
    { from: point.scheduledRate, to: rate, fillColor },
  ];
}
