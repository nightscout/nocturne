import { DashboardVisibility, NotificationUrgency } from "#lib/api/index.js";
import { urgencyRank } from "#lib/utils/notification-urgency.js";

/** The urgency a tracker must reach to show; null shows always, undefined never. */
const SHOWN_FROM: Record<
  DashboardVisibility,
  NotificationUrgency | null | undefined
> = {
  [DashboardVisibility.Off]: undefined,
  [DashboardVisibility.Always]: null,
  [DashboardVisibility.Info]: NotificationUrgency.Info,
  [DashboardVisibility.Warn]: NotificationUrgency.Warn,
  [DashboardVisibility.Hazard]: NotificationUrgency.Hazard,
  [DashboardVisibility.Urgent]: NotificationUrgency.Urgent,
};

/**
 * Whether a tracker that has reached `reached` (null before its first step)
 * shows at `visibility`.
 */
export function shownAtVisibility(
  reached: NotificationUrgency | null | undefined,
  visibility: DashboardVisibility
): boolean {
  const shownFrom = SHOWN_FROM[visibility];
  if (shownFrom === undefined) return false;
  return urgencyRank(reached) >= urgencyRank(shownFrom);
}

/**
 * A stored visibility in any letter case; empty, missing or unknown reads as
 * Always.
 */
export function readDashboardVisibility(
  stored: string | null | undefined
): DashboardVisibility {
  const lower = stored?.toLowerCase();
  return (
    Object.values(DashboardVisibility).find((v) => v.toLowerCase() === lower) ??
    DashboardVisibility.Always
  );
}
