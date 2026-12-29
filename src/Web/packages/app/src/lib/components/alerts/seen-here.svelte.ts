import type { ActiveExcursionResponse } from "@nocturne/api-client";
import { rememberedIds } from "./remembered-ids.svelte";

/**
 * Alarms someone pressed Seen on from this device. A public link is one viewer to the server
 * however many screens open it, so its receipt cannot say which screen saw the alarm; this does.
 * Kept in localStorage so a tablet that reloads does not show the alarm again.
 */
const seenOnThisDevice = rememberedIds("nocturne:alerts-seen-here", () => localStorage);

export function markSeenOnThisDevice(id: string): void {
  seenOnThisDevice.add(id);
}

/**
 * Whether a viewer without an account has already seen this alarm here. A guest link is one device,
 * so its own receipt also counts; a public link's receipt may come from another screen, so only
 * this device's press does.
 */
export function seenHere(
  alert: ActiveExcursionResponse,
  viewer: { hasAccount: boolean; isShareHost: boolean }
): boolean {
  if (viewer.hasAccount) return false;
  if (seenOnThisDevice.has(alert.id ?? "")) return true;
  return !viewer.isShareHost && !!alert.receipts?.length;
}
