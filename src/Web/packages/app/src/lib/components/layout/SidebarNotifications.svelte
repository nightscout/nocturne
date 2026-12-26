<script lang="ts">
  import * as Popover from "#lib/components/ui/popover/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import Bell from "@lucide/svelte/icons/bell";
  import ChevronRight from "@lucide/svelte/icons/chevron-right";
  import { cn } from "#lib/utils/index.js";
  import { tryGetRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { toast } from "svelte-sonner";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import { resolve } from "$app/paths";
  import { markAllAsRead } from "#lib/api/generated/notifications.generated.remote.js";
  import CheckCheck from "@lucide/svelte/icons/check-check";
  import Sparkles from "@lucide/svelte/icons/sparkles";
  import X from "@lucide/svelte/icons/x";
  import { getTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";
  import { NotificationUrgency } from "@nocturne/api-client";
  import { urgencyRank } from "#lib/utils/notification-urgency.js";
  import { SEVERITY_STYLES, type AlertLevel } from "#lib/utils/severity-style.js";
  import {
    EmptyState,
    ReadFailed,
    ReadGapNote,
    ReadPending,
  } from "#lib/components/shared/index.js";
  import NotificationItem from "./NotificationItem.svelte";
  import { activeProfileManager } from "#lib/utils/profile-manager.svelte.js";
  import NotificationDialogs from "./NotificationDialogs.svelte";
  import { createNotificationActions, sortNotifications } from "./notification-actions.svelte.js";
  import DndPanel from "#lib/components/alerts/DndPanel.svelte";

  // Get the realtime store for reactive notification data
  const realtimeStore = tryGetRealtimeStore();

  // State
  let isOpen = $state(false);
  const inBell = $derived((realtimeStore?.inAppNotifications ?? []).filter((n) => n.shownInBell));
  const sortedNotifications = $derived(sortNotifications(inBell));
  const actions = createNotificationActions(() => (isOpen = false));

  // Total active notifications drive the list / empty state; unread ones drive the
  // bell badge so the count clears when everything is marked read.
  const totalCount = $derived(inBell.length);
  const hiddenCount = $derived((realtimeStore?.inAppNotifications.length ?? 0) - totalCount);
  const readFailed = $derived(realtimeStore?.readFailed("notifications") ?? false);
  const readPending = $derived(realtimeStore?.awaitsFirstRead("notifications") ?? false);
  const unread = $derived(inBell.filter((n) => !n.readAt));
  const unreadCount = $derived(unread.length);

  // What waits for a later session after this one's automatic opening went to something else.
  const takeovers = getTakeoverQueue();
  const toSee = $derived(takeovers?.waiting ?? []);
  const toSeeHeadingId = $props.id();
  const badgeCount = $derived(unreadCount + toSee.length);

  // Badge color reflects the highest urgency among unread notifications
  const highestUnread = $derived(Math.max(-1, ...unread.map((n) => urgencyRank(n.urgency))));
  const badgeLevel = $derived<AlertLevel>(
    highestUnread >= urgencyRank(NotificationUrgency.Urgent)
      ? "urgent"
      : highestUnread >= urgencyRank(NotificationUrgency.Hazard)
        ? "hazard"
        : "warn"
  );

  async function handleMarkAllRead() {
    const mark = realtimeStore?.markNotificationsRead((n) => n.shownInBell);
    try {
      await markAllAsRead();
      mark?.settle();
    } catch (err) {
      mark?.restore();
      toast.error(describeSubmitError(err));
    }
  }
</script>

<svelte:boundary>
  <Popover.Root bind:open={isOpen}>
    <Popover.Trigger>
      {#snippet child({ props }: { props: Record<string, unknown> })}
        <Button
          {...props}
          variant="ghost"
          size="icon-sm"
          class="relative"
          aria-label="Notifications"
        >
          <Bell class="h-4 w-4" />
          {#if badgeCount > 0}
            <span
              class={cn(
                "absolute -top-1 -right-1 flex h-4 min-w-4 items-center justify-center rounded-full px-1 text-2xs font-medium",
                SEVERITY_STYLES[badgeLevel].solid
              )}
            >
              {badgeCount}
            </span>
          {/if}
        </Button>
      {/snippet}
    </Popover.Trigger>
    <Popover.Content align="end" class="w-80 p-0">
      <div class="flex items-center justify-between border-b px-4 py-3">
        <h4 class="text-sm font-semibold">Notifications</h4>
        <div class="flex items-center gap-3">
          {#if unreadCount > 0}
            <Button variant="ghost-muted" size="xs" onclick={handleMarkAllRead}>
              <CheckCheck class="h-3.5 w-3.5" />
              Mark all read
            </Button>
          {/if}
          <a
            href={resolve("/(authenticated)/settings/notifications")}
            class="text-xs text-muted-foreground hover:underline"
          >
            Manage
          </a>
        </div>
      </div>

      <DndPanel onNavigate={() => (isOpen = false)} />

      {#if toSee.length > 0}
        <section aria-labelledby={toSeeHeadingId} class="border-b" data-testid="to-see">
          <h5 id={toSeeHeadingId} class="px-3 pt-3 text-xs font-medium text-muted-foreground">
            To see
          </h5>
          <ul>
            {#each toSee as item (item.id)}
              <li class="flex items-start gap-3 p-3">
                <Sparkles class="mt-0.5 h-4 w-4 shrink-0" />
                <div class="min-w-0 flex-1">
                  <p class="text-sm font-semibold">{item.title}</p>
                  <p class="mt-0.5 text-xs opacity-75">{item.description}</p>
                </div>
                <Button
                  size="xs"
                  variant="outline"
                  onclick={() => {
                    isOpen = false;
                    item.open();
                  }}
                >
                  Open
                </Button>
                <Button size="icon-xs" variant="ghost" aria-label="Dismiss" onclick={item.dismiss}>
                  <X />
                </Button>
              </li>
            {/each}
          </ul>
        </section>
      {/if}

      {#if readFailed && (totalCount > 0 || toSee.length > 0)}
        <ReadGapNote class="px-3 pt-3" />
      {/if}

      {#if totalCount === 0 && toSee.length === 0 && readFailed}
        <ReadFailed
          compact
          message="Could not load the notifications. Reload the page to try again."
        />
      {:else if totalCount === 0 && toSee.length === 0 && readPending}
        <ReadPending />
      {:else if totalCount === 0 && toSee.length === 0}
        <EmptyState
          art="chat-bubble"
          size="compact"
          title={hiddenCount > 0 ? "No notifications in the bell" : "No active notifications"}
          body={
            hiddenCount > 0
              ? "Notifications you hid from the bell are on the notifications page."
              : undefined
          }
        >
          {#snippet action()}
            <a href={resolve("notifications")} class="text-xs text-primary hover:underline">
              View notifications
            </a>
          {/snippet}
        </EmptyState>
      {:else if totalCount > 0}
        <div class="max-h-[350px] overflow-y-auto">
          {#each sortedNotifications as notification (notification.id)}
            <NotificationItem
              {notification}
              profileManager={activeProfileManager}
              onAction={(action) => actions.handleAction(notification, action)}
            />
          {/each}
        </div>
      {/if}

      <div class="border-t p-2">
        <a
          href={resolve("notifications")}
          class="flex items-center justify-between rounded-md px-2 py-1.5 text-sm hover:bg-muted"
          onclick={() => (isOpen = false)}
        >
          <span>View all notifications</span>
          <ChevronRight class="h-4 w-4" />
        </a>
      </div>
    </Popover.Content>
  </Popover.Root>

  <NotificationDialogs {actions} />

  {#snippet failed()}
    <Button
      variant="ghost"
      size="icon-sm"
      class="relative"
      aria-label="Notifications unavailable"
      disabled
    >
      <Bell class="h-4 w-4 text-muted-foreground" />
    </Button>
  {/snippet}
</svelte:boundary>
