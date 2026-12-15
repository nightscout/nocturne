import {
  NotificationUrgency,
  type LegacyFallbackDto,
  type TrackerInstanceDto,
  type TrackerThresholdTimeDto,
} from "#lib/api/index.js";
import { urgencyRank } from "#lib/utils/notification-urgency.js";

/** A running tracker, or a legacy age read as the tracker converting it would run. */
type Scheduled = Pick<TrackerInstanceDto, "schedule"> | Pick<LegacyFallbackDto, "schedule">;

/**
 * The most urgent step of a schedule that has fired by `now`. The schedule's times come resolved
 * from the server, exactly as the steps' alert rules fire, so this only compares them with the
 * clock.
 */
export function reachedStep(
  scheduled: Scheduled,
  now: number
): TrackerThresholdTimeDto | undefined {
  let reached: TrackerThresholdTimeDto | undefined;
  for (const step of scheduled.schedule ?? []) {
    if (!step.firesAt || Date.parse(step.firesAt) > now) continue;
    if (urgencyRank(step.urgency) > urgencyRank(reached?.urgency)) reached = step;
  }
  return reached;
}

/** The urgency of {@link reachedStep}, or null before the first step fires. */
export function reachedUrgency(scheduled: Scheduled, now: number): NotificationUrgency | null {
  return reachedStep(scheduled, now)?.urgency ?? null;
}

/**
 * Whether a server-resolved show time (`shownFrom`) has passed at `now`; a tracker with no show
 * time never shows. The server decides the time, so this only compares it with the clock.
 */
export function hasShown(shownFrom: string | null | undefined, now: number): boolean {
  return !!shownFrom && Date.parse(shownFrom) <= now;
}
