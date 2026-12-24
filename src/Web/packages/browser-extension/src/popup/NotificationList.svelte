<script lang="ts">
  import { Button } from "@nocturne/ui/ui/button";
  import CheckCheck from "@lucide/svelte/icons/check-check";
  import type { InAppNotificationDto, NotificationActionDto } from "@nocturne/api-client";
  import NotificationItem from "@nocturne/app/components/layout/NotificationItem.svelte";
  import { sortNotifications } from "@nocturne/app/components/layout/notification-destinations.ts";
  import type { Nocturne } from "../lib/api";
  import { describeError } from "../lib/errors";
  import { openServerPage, runNotificationAction } from "../lib/notification-actions";

  let {
    notifications,
    api,
    onChange,
  }: {
    notifications: InAppNotificationDto[];
    api: Nocturne;
    onChange: () => void;
  } = $props();

  let error = $state<string | null>(null);

  const sorted = $derived(sortNotifications(notifications.filter((n) => n.shownInBell)));
  const unreadCount = $derived(sorted.filter((n) => !n.readAt).length);

  async function handleAction(notification: InAppNotificationDto, action: NotificationActionDto, event: MouseEvent) {
    event.preventDefault();
    error = null;
    try {
      const page = await runNotificationAction(api, notification, action);
      if (page) await openServerPage(page);
    } catch (e) {
      error = describeError(e);
    } finally {
      onChange();
    }
  }

  async function markAllRead() {
    error = null;
    try {
      await api.notifications.markAllAsRead();
    } catch (e) {
      error = describeError(e);
    } finally {
      onChange();
    }
  }
</script>

<section aria-label="Notifications">
  <div class="flex items-center justify-between border-b px-3 py-2">
    <h2 class="text-sm font-semibold">Notifications</h2>
    <div class="flex items-center gap-3">
      {#if unreadCount > 0}
        <Button variant="ghost-muted" size="xs" onclick={markAllRead}>
          <CheckCheck class="h-3.5 w-3.5" />
          Mark all read
        </Button>
      {/if}
      <a href="{api.server}/notifications" class="text-xs text-muted-foreground hover:underline">Manage</a>
    </div>
  </div>
  {#if error}
    <p class="border-b px-3 py-2 text-xs text-destructive" role="alert">{error}</p>
  {/if}
  {#if sorted.length === 0}
    <p class="px-3 py-6 text-center text-sm text-muted-foreground">No active notifications.</p>
  {:else}
    <div class="max-h-80 overflow-y-auto">
      {#each sorted as notification (notification.id)}
        <NotificationItem {notification} onAction={(action, event) => handleAction(notification, action, event)} />
      {/each}
    </div>
  {/if}
</section>
