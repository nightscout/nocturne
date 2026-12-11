import { describe, expect, it, vi } from "vitest";
import {
  NotificationUrgency,
  type InAppNotificationDto,
} from "#lib/api/index.js";

vi.mock("$app/navigation", () => ({ goto: vi.fn() }));
vi.mock("$app/paths", () => ({ resolve: vi.fn() }));
vi.mock("svelte-sonner", () => ({ toast: {} }));
vi.mock("#lib/api/generated/notifications.generated.remote.js", () => ({
  executeAction: vi.fn(),
  markAsRead: vi.fn(),
}));
vi.mock("#lib/stores/realtime-store.svelte.js", () => ({
  tryGetRealtimeStore: vi.fn(),
}));

const { sortNotifications } = await import("./notification-actions.svelte");

const note = (
  id: string,
  urgency: NotificationUrgency | undefined,
  createdAt: string
): InAppNotificationDto => ({
  id,
  urgency,
  createdAt,
  shownInBell: true,
  raisedOnDevice: false,
});

const ids = (list: InAppNotificationDto[]) => list.map((n) => n.id);

describe("sortNotifications", () => {
  it("puts the most urgent first, from Urgent through Hazard and Warn to Info", () => {
    const sorted = sortNotifications([
      note("info", NotificationUrgency.Info, "2026-01-01T00:00:00Z"),
      note("urgent", NotificationUrgency.Urgent, "2026-01-01T00:00:00Z"),
      note("warn", NotificationUrgency.Warn, "2026-01-01T00:00:00Z"),
      note("hazard", NotificationUrgency.Hazard, "2026-01-01T00:00:00Z"),
    ]);
    expect(ids(sorted)).toEqual(["urgent", "hazard", "warn", "info"]);
  });

  it("puts the newest first within one urgency", () => {
    const sorted = sortNotifications([
      note("older", NotificationUrgency.Warn, "2026-01-01T00:00:00Z"),
      note("newer", NotificationUrgency.Warn, "2026-01-02T00:00:00Z"),
    ]);
    expect(ids(sorted)).toEqual(["newer", "older"]);
  });

  it("reads a notification with no urgency as Info", () => {
    const sorted = sortNotifications([
      note("none", undefined, "2026-01-02T00:00:00Z"),
      note("info", NotificationUrgency.Info, "2026-01-01T00:00:00Z"),
      note("warn", NotificationUrgency.Warn, "2026-01-01T00:00:00Z"),
    ]);
    expect(ids(sorted)).toEqual(["warn", "none", "info"]);
  });
});
