import { toast } from "svelte-sonner";
import { describeSubmitError, errorStatus } from "#lib/forms/submit-error.js";
import { lazyComponent } from "#lib/utils/lazy-component.svelte.js";
import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
import {
  dismissNotification,
  executeAction,
  markAsRead,
} from "#lib/api/generated/notifications.generated.remote.js";
import type { InAppNotificationDto, NotificationActionDto } from "@nocturne/api-client";
import { notificationActionPlan } from "./notification-destinations.js";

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

  async function handleAction(notification: InAppNotificationDto, action: NotificationActionDto) {
    onAction?.();
    const { id } = notification;
    const { actionId } = action;
    if (!id || !actionId) return;

    const { opens, then } = notificationActionPlan(notification, action);
    if (opens?.kind === "dialog") {
      if (opens.dialog === "meal-match-review") {
        reviewNotification = notification;
        mealMatchReviewDialog.open = true;
      } else {
        releaseNotification = notification;
        releaseNotesDialog.open = true;
      }
    }

    if (then === "read") markRead(id);
    // The button of a link or a page is itself the link (`NotificationItem`), so nothing opens here.
    else if (then === "archive") await archiveWith(id, () => dismissNotification(id));
    else if (then === "run") await archiveWith(id, () => executeAction({ id, actionId }));
  }

  // Every action the server runs from here archives the notification, so the list
  // drops it at once; the notificationArchived broadcast confirms it.
  async function archiveWith(id: string, send: () => Promise<unknown>) {
    const removal = realtimeStore?.removeNotification(id);
    try {
      await send();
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
    const mark = realtimeStore?.markNotificationsRead((n) => n.id === id);
    try {
      await markAsRead(id);
      mark?.settle();
    } catch (err) {
      mark?.restore();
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
