import { goto } from "$app/navigation";
import { resolve } from "$app/paths";
import { toast } from "svelte-sonner";
import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import {
  executeAction,
  markAsRead,
} from "#lib/api/generated/notifications.generated.remote.js";
import {
  InAppNotificationType,
  NotificationUrgency,
  type InAppNotificationDto,
} from "@nocturne/api-client";

const URGENCY_ORDER: Record<string, number> = {
  [NotificationUrgency.Urgent]: 0,
  [NotificationUrgency.Hazard]: 1,
  [NotificationUrgency.Warn]: 2,
  [NotificationUrgency.Info]: 3,
};

/** Most urgent first, then newest first. */
export function sortNotifications(
  notifications: readonly InAppNotificationDto[]
): InAppNotificationDto[] {
  return [...notifications].sort((a, b) => {
    const urgencyA = URGENCY_ORDER[a.urgency ?? NotificationUrgency.Info] ?? 3;
    const urgencyB = URGENCY_ORDER[b.urgency ?? NotificationUrgency.Info] ?? 3;
    if (urgencyA !== urgencyB) return urgencyA - urgencyB;
    const timeA = a.createdAt ? Date.parse(a.createdAt) : 0;
    const timeB = b.createdAt ? Date.parse(b.createdAt) : 0;
    return timeB - timeA;
  });
}

/**
 * What an in-app notification's actions do, for every place that lists them. The dialogs some
 * actions open are rendered by `NotificationDialogs`, which must outlive the list.
 *
 * Call during component initialization: the dialogs load from an `$effect`.
 *
 * @param onAction runs before any action, for a list that closes itself.
 */
export function createNotificationActions(onAction?: () => void) {
  const realtimeStore = tryGetRealtimeStore();
  const mealMatchReviewDialog = lazyComponent(
    () => import("#lib/components/meal-matching/MealMatchReviewDialog.svelte"),
  );
  let reviewNotification = $state<InAppNotificationDto | null>(null);
  const releaseNotesDialog = lazyComponent(
    () => import("#lib/components/notifications/ReleaseNotesDialog.svelte"),
  );
  let releaseNotification = $state<InAppNotificationDto | null>(null);

  // Every action the server runs from here archives the notification, so the list
  // drops it at once; the notificationArchived broadcast confirms it.
  async function handleAction(
    notification: InAppNotificationDto,
    actionId: string
  ) {
    onAction?.();
    if (!notification.id) return;

    if (
      notification.type === InAppNotificationType.MealMatchingSuggestedMatch &&
      actionId === "review"
    ) {
      reviewNotification = notification;
      mealMatchReviewDialog.open = true;
      return;
    }

    // Compression-low review navigates to the review page rather than executing a
    // server action (which would just archive it). Mark it read on the way so the
    // badge clears; the notification auto-archives once its suggestions are resolved.
    if (
      notification.type === InAppNotificationType.GlucoseCompressionLowReview &&
      actionId === "review"
    ) {
      markRead(notification.id);
      goto(resolve('reports/data-quality/compression-lows'));
      return;
    }

    // The release notes open in a dialog. The notice stays until the owner dismisses it or a
    // newer one supersedes it.
    if (actionId === "release_notes") {
      markRead(notification.id);
      releaseNotification = notification;
      releaseNotesDialog.open = true;
      return;
    }

    if (notification.type === InAppNotificationType.AlertChannelNotSending && actionId === "open_rule") {
      markRead(notification.id);
      return;
    }

    if (
      (notification.type === InAppNotificationType.TeamStaffWaiting || notification.type === InAppNotificationType.TeamStaffJoined) &&
      actionId === "open_team"
    ) {
      markRead(notification.id);
      return;
    }

    if (notification.type === InAppNotificationType.DataRejectedUploads && actionId === "review") {
      markRead(notification.id);
      goto(resolve('reports/data-quality/rejected-uploads'));
      return;
    }

    if (notification.type === InAppNotificationType.ProfileRawMmolValues && actionId === "review") {
      markRead(notification.id);
      goto(resolve("settings/profile"));
      return;
    }

    if (
      notification.type === InAppNotificationType.SystemInstanceKeyChanged ||
      notification.type === InAppNotificationType.SystemInstanceKeyChangedPlatform
    ) {
      if (actionId === "open_connectors") {
        markRead(notification.id);
        goto(resolve("settings/connectors"));
        return;
      }
      if (actionId === "open_alerts") {
        markRead(notification.id);
        goto(resolve("alerts"));
        return;
      }
      if (actionId === "open_platform_settings") {
        markRead(notification.id);
        goto(resolve("settings/admin?tab=integrations"));
        return;
      }
    }

    // A connector asking for a new sign-in is answered in its settings page, which the server
    // cannot open; the notice comes down by itself once a sync no longer asks.
    if (
      (notification.type === InAppNotificationType.ConnectorReconnectRequired ||
        notification.type === InAppNotificationType.ConnectorReconnectSoon) &&
      actionId === "open" &&
      notification.sourceId
    ) {
      markRead(notification.id);
      goto(resolve(`settings/connectors/${notification.sourceId.toLowerCase()}`));
      return;
    }

    const removal = realtimeStore?.removeNotification(notification.id);
    try {
      await executeAction({ id: notification.id, actionId });
      removal?.settle();
    } catch (err) {
      // A 404 means the notification is already gone, so putting it back would only
      // offer the same failing action again.
      if (errorStatus(err) === 404) removal?.release();
      else removal?.restore();
      toast.error(describeSubmitError(err));
    }
  }

  async function markRead(id: string) {
    const restore = realtimeStore?.markNotificationsRead((n) => n.id === id);
    try {
      await markAsRead(id);
    } catch (err) {
      restore?.();
      toast.error(describeSubmitError(err));
    }
  }

  // Accepting or dismissing the match archives its notification on the server.
  function handleReviewComplete() {
    if (reviewNotification?.id) realtimeStore?.removeNotification(reviewNotification.id).settle();
    reviewNotification = null;
  }

  return {
    handleAction,
    handleReviewComplete,
    mealMatchReviewDialog,
    releaseNotesDialog,
    get reviewNotification() {
      return reviewNotification;
    },
    set reviewNotification(value: InAppNotificationDto | null) {
      reviewNotification = value;
    },
    get releaseNotification() {
      return releaseNotification;
    },
  };
}

export type NotificationActions = ReturnType<typeof createNotificationActions>;
