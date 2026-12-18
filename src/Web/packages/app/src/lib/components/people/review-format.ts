import { hourLabel } from "#lib/utils/formatting.js";

/** An hour of the day on the viewer's clock, as a time axis labels it. */
export function hourOfDay(hour: number): string {
  return hourLabel(new Date(2000, 0, 1, hour));
}

/** Shown where a figure is null. */
export const NO_FIGURE = "-";

export type ChangeDirection = "up" | "down" | "none";

export interface Change {
  direction: ChangeDirection;
  /** The size in whole points, as shown. */
  points: number;
  /** A real change that rounds to no whole point: shown as under 1, with its direction. */
  underOne: boolean;
}

/** The change as displayed. Only a change of exactly zero has no direction. Null when there is none. */
export function displayChange(change: number | null | undefined): Change | null {
  if (change == null) return null;
  if (change === 0) return { direction: "none", points: 0, underOne: false };
  const direction = change > 0 ? "up" : "down";
  const points = Math.round(Math.abs(change));
  return { direction, points, underOne: points === 0 };
}
