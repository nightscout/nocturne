import { goto } from "$app/navigation";
import { toast } from "svelte-sonner";
import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import { executeAction, markAsRead } from "#lib/api/generated/notifications.generated.remote.js";
import type { InAppNotificationDto } from "@nocturne/api-client";
import { notificationDestination } from "./notification-destinations.js";

export { sortNotifications } from "./notification-destinations.js";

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
    () => import("#lib/components/meal-matching/MealMatchReviewDialog.svelte")
  );
  let reviewNotification = $state<InAppNotificationDto | null>(null);
  const releaseNotesDialog = lazyComponent(
    () => import("#lib/components/notifications/ReleaseNotesDialog.svelte")
  );
  let releaseNotification = $state<InAppNotificationDto | null>(null);

  // Every action the server runs from here archives the notification, so the list
  // drops it at once; the notificationArchived broadcast confirms it.
  async function handleAction(notification: InAppNotificationDto, actionId: string) {
    onAction?.();
    if (!notification.id) return;

    const destination = notificationDestination(notification, actionId);
    if (destination?.kind === "dialog") {
      if (destination.dialog === "meal-match-review") {
        reviewNotification = notification;
        mealMatchReviewDialog.open = true;
      } else {
        markRead(notification.id);
        releaseNotification = notification;
        releaseNotesDialog.open = true;
      }
      return;
    }
    if (destination) {
      markRead(notification.id);
      // eslint-disable-next-line svelte/no-navigation-without-resolve -- notificationDestination resolves every page from a literal route
      if (destination.kind === "page") goto(destination.href);
      return;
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
