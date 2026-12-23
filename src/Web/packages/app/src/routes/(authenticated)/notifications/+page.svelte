<script lang="ts">
  import { formatAge } from "#lib/components/trackers/age.svelte.js";
  import { resolve } from "$app/paths";
  import { SEVERITY_STYLES } from "#lib/utils/severity-style.js";
  import { startOfDay, toDayString } from "#lib/utils/date-range.js";
  import { formatDayTime, formatLongDate } from "#lib/utils/formatting.js";
  import {
    Card,
    CardContent,
    CardDescription,
    CardHeader,
    CardTitle,
  } from "#lib/components/ui/card/index.js";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Badge } from "#lib/components/ui/badge/index.js";
  import { Skeleton } from "#lib/components/ui/skeleton/index.js";
  import { Item } from "#lib/components/ui/item/index.js";
  import Bell from "@lucide/svelte/icons/bell";
  import History from "@lucide/svelte/icons/history";
  import Clock from "@lucide/svelte/icons/clock";
  import Check from "@lucide/svelte/icons/check";
  import AlertTriangle from "@lucide/svelte/icons/triangle-alert";
  import AlertCircle from "@lucide/svelte/icons/circle-alert";
  import Timer from "@lucide/svelte/icons/timer";
  import Info from "@lucide/svelte/icons/info";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Settings2 from "@lucide/svelte/icons/settings-2";
  import ChevronDown from "@lucide/svelte/icons/chevron-down";
  import { EmptyState, ReadFailed } from "#lib/components/shared/index.js";
  import { cn } from "#lib/utils/index.js";
  import { getRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import * as trackersRemote from "#lib/api/generated/trackers.generated.remote.js";
  import { remoteErrorMessage } from "#lib/api/remote-error.js";
  import { CompletionReason, type TrackerInstanceDto } from "#lib/api/index.js";

  import type { PageData } from "./$types";
  import NotificationItem from "#lib/components/layout/NotificationItem.svelte";
  import { activeProfileManager } from "#lib/utils/profile-manager.svelte.js";
  import NotificationDialogs from "#lib/components/layout/NotificationDialogs.svelte";
  import {
    createNotificationActions,
    sortNotifications,
  } from "#lib/components/layout/notification-actions.svelte.js";
  import { refreshHistoryOnTrackerChange } from "#lib/components/trackers/refresh-history-on-tracker-change.svelte.js";
  import * as Collapsible from "#lib/components/ui/collapsible/index.js";
  import { untrack } from "svelte";

  const { data }: { data: PageData } = $props();

  // Get the realtime store for reactive tracker data
  const realtimeStore = getRealtimeStore();

  const historyQuery = trackersRemote.getInstanceHistory(undefined);
  refreshHistoryOnTrackerChange(historyQuery);

  const inAppNotifications = $derived(sortNotifications(realtimeStore.inAppNotifications));
  const actions = createNotificationActions();

  // Use active tracker notifications from realtime store
  const trackerNotifications = $derived(realtimeStore.trackerNotifications);

  // Count by level for display
  const urgentCount = $derived(trackerNotifications.filter((n) => n.level === "urgent").length);

  const hazardCount = $derived(trackerNotifications.filter((n) => n.level === "hazard").length);
  const warnCount = $derived(trackerNotifications.filter((n) => n.level === "warn").length);

  // Completion reason labels
  const completionReasonLabels: Record<CompletionReason, string> = {
    [CompletionReason.Completed]: "Completed",
    [CompletionReason.Expired]: "Expired",
    [CompletionReason.Other]: "Other",
    [CompletionReason.Failed]: "Failed",
    [CompletionReason.FellOff]: "Fell off",
    [CompletionReason.ReplacedEarly]: "Replaced early",
    [CompletionReason.Empty]: "Empty",
    [CompletionReason.Refilled]: "Refilled",
    [CompletionReason.Attended]: "Attended",
    [CompletionReason.Rescheduled]: "Rescheduled",
    [CompletionReason.Cancelled]: "Canceled",
    [CompletionReason.Missed]: "Missed",
  };

  // Format date
  function formatDate(dateStr: string | undefined): string {
    if (!dateStr) return "";
    return formatDayTime(dateStr);
  }

  // Get level icon
  function getLevelIcon(level: string) {
    switch (level) {
      case "urgent":
        return AlertCircle;
      case "hazard":
        return AlertTriangle;
      case "warn":
        return Timer;
      default:
        return Info;
    }
  }

  // Build notification message
  function buildMessage(
    instance: TrackerInstanceDto & { level: string; reachedDescription?: string }
  ): string {
    if (instance.reachedDescription) return instance.reachedDescription;

    switch (instance.level) {
      case "urgent":
        return "Change urgently";
      case "hazard":
        return "Change soon";
      case "warn":
        return "Change coming up";
      default:
        return `Active for ${Math.floor(instance.ageHours ?? 0)}h`;
    }
  }

  function groupHistoryByDate(
    instances: TrackerInstanceDto[]
  ): Record<string, TrackerInstanceDto[]> {
    const groups: Record<string, TrackerInstanceDto[]> = {};
    for (const instance of instances) {
      const date = new Date(instance.completedAt ?? instance.startedAt ?? new Date());
      const key = toDayString(date);
      if (!groups[key]) groups[key] = [];
      groups[key].push(instance);
    }
    return groups;
  }

  // Collapsible state for history groups
  let expandedGroups = $state<Record<string, boolean>>({});

  function ensureGroupsInitialized(
    groups: Record<string, TrackerInstanceDto[]>
  ): Record<string, TrackerInstanceDto[]> {
    const keys = Object.keys(groups);
    untrack(() => {
      const alreadyInitialized = keys.some((k) => expandedGroups[k] !== undefined);
      if (alreadyInitialized) return;
      for (let i = 0; i < keys.length; i++) {
        expandedGroups[keys[i]] = i === 0;
      }
    });
    return groups;
  }

  // Helper to toggle group
  function toggleGroup(date: string) {
    expandedGroups[date] = !expandedGroups[date];
  }

  // Helper to check if group is expanded
  function isExpanded(date: string): boolean {
    return expandedGroups[date] ?? false;
  }

  // Total active count for header
  const totalActiveCount = $derived(inAppNotifications.length + trackerNotifications.length);
  const notificationsFailed = $derived(realtimeStore.readFailed("notifications"));
  const trackersFailed = $derived(realtimeStore.readFailed("trackers"));
</script>

<svelte:head>
  <title>Notifications - Nocturne</title>
</svelte:head>

<div class="container mx-auto p-6 max-w-4xl">
  <!-- Header -->
  <div class="mb-8">
    <div class="flex items-center gap-3 mb-2">
      <div class="flex h-12 w-12 items-center justify-center rounded-lg bg-primary/10">
        <Bell class="size-6 text-primary" />
      </div>
      <div class="flex-1">
        <div class="flex items-center gap-3">
          <h1 class="text-3xl font-bold tracking-tight">Notifications</h1>
          {#if totalActiveCount > 0}
            <Badge variant="destructive">{totalActiveCount} active</Badge>
          {/if}
        </div>
        <p class="text-muted-foreground">View and manage all notifications and alerts</p>
      </div>
    </div>
  </div>

  <div class="space-y-6">
    {#if data.canViewRealtimeData && !realtimeStore.isReady}
      <Skeleton class="h-40 w-full rounded-lg" data-testid="notifications-loading" />
    {:else if totalActiveCount === 0 && (notificationsFailed || trackersFailed)}
      <ReadFailed
        message={
          notificationsFailed && trackersFailed
            ? "Could not load the notifications and tracker alerts. Reload the page to try again."
            : notificationsFailed
              ? "Could not load the notifications. Reload the page to try again."
              : "Could not load the tracker alerts. Reload the page to try again."
        }
      />
    {:else if totalActiveCount === 0}
      <EmptyState art="confirmation-mark" title="No active notifications or tracker alerts" />
    {:else}
      <Card>
        <CardHeader>
          <CardTitle class="flex items-center gap-2">
            <Bell class="h-5 w-5 text-muted-foreground" />
            Notifications
          </CardTitle>
          <CardDescription>Messages from Nocturne</CardDescription>
        </CardHeader>
        <CardContent>
          {#if inAppNotifications.length === 0 && notificationsFailed}
            <ReadFailed
              compact
              message="Could not load the notifications. Reload the page to try again."
            />
          {:else if inAppNotifications.length === 0}
            <p class="text-sm text-muted-foreground">No active notifications</p>
          {:else}
            <div class="divide-y rounded-lg border">
              {#each inAppNotifications as notification (notification.id)}
                <NotificationItem
                  {notification}
                  profileManager={activeProfileManager}
                  onAction={(actionId) => actions.handleAction(notification, actionId)}
                />
              {/each}
            </div>
          {/if}
        </CardContent>
      </Card>

      <!-- Tracker Notifications Section -->
      <Card>
        <CardHeader class="flex flex-row items-center justify-between">
          <div>
            <CardTitle class="flex items-center gap-2">
              <Timer class="h-5 w-5 text-severity-hazard" />
              Tracker alerts
            </CardTitle>
            <CardDescription>Consumable and reminder notifications</CardDescription>
          </div>
          <div class="flex items-center gap-2">
            {#if urgentCount > 0}
              <Badge variant="severity-urgent">{urgentCount} urgent</Badge>
            {/if}
            {#if hazardCount > 0}
              <Badge variant="severity-hazard">{hazardCount} hazard</Badge>
            {/if}
            {#if warnCount > 0}
              <Badge variant="severity-warn">{warnCount} warning</Badge>
            {/if}
            <a href={resolve("trackers")}>
              <Button variant="outline" size="sm">
                <Settings2 class="h-4 w-4 mr-2" />
                Manage
              </Button>
            </a>
          </div>
        </CardHeader>
        <CardContent>
          {#if trackerNotifications.length === 0 && trackersFailed}
            <ReadFailed
              compact
              message="Could not load the tracker alerts. Reload the page to try again."
            />
          {:else if trackerNotifications.length === 0}
            <p class="text-sm text-muted-foreground">No active tracker alerts</p>
          {:else}
            <div class="space-y-3">
              {#each trackerNotifications as notification (notification.id)}
                {@const LevelIcon = getLevelIcon(notification.level)}
                <div
                  class={cn(
                    "flex items-start gap-3 p-4 rounded-lg border",
                    SEVERITY_STYLES[notification.level].tint
                  )}
                >
                  <div class="flex-shrink-0 mt-0.5">
                    <LevelIcon class="h-5 w-5" />
                  </div>
                  <div class="flex-1 min-w-0">
                    <div class="flex items-center justify-between gap-2">
                      <span class="font-medium">
                        {notification.definitionName}
                      </span>
                      <Badge variant="outline" class="ml-auto">
                        {formatAge(notification.ageHours ?? 0)}
                      </Badge>
                    </div>
                    <p class="text-sm mt-1 opacity-75">
                      {buildMessage(notification)}
                    </p>
                    {#if notification.startedAt}
                      <p class="text-xs mt-1 opacity-50">
                        Started {formatDate(notification.startedAt)}
                      </p>
                    {/if}
                  </div>
                </div>
              {/each}
            </div>
          {/if}
        </CardContent>
      </Card>
    {/if}

    <!-- History Section -->
    <Card>
      <CardHeader>
        <CardTitle class="flex items-center gap-2">
          <History class="h-5 w-5 text-muted-foreground" />
          Notification history
        </CardTitle>
        <CardDescription>Past tracker notifications and completions</CardDescription>
      </CardHeader>
      <CardContent>
        <svelte:boundary>
          {#snippet pending()}
            <div class="flex items-center justify-center py-12">
              <Loader2 class="h-8 w-8 animate-spin text-muted-foreground" />
            </div>
          {/snippet}
          {#snippet failed(error, reset)}
            <div class="py-6 text-center">
              <AlertTriangle class="h-8 w-8 text-destructive mx-auto mb-2" />
              <p class="text-destructive">
                {remoteErrorMessage(error, "Failed to load notification data")}
              </p>
              <Button variant="outline" class="mt-4" onclick={reset}>Retry</Button>
            </div>
          {/snippet}

          {@const historyInstances = (await historyQuery) ?? []}
          {@const groupedHistory = ensureGroupsInitialized(groupHistoryByDate(historyInstances))}

          {#if historyInstances.length === 0}
            <EmptyState
              art="clock"
              title="No history yet"
              body="Completed trackers will appear here"
            />
          {:else}
            <div class="space-y-4">
              {#each Object.entries(groupedHistory) as [date, instances] (date)}
                <Collapsible.Root
                  open={isExpanded(date)}
                  onOpenChange={() => toggleGroup(date)}
                  variant="outline"
                >
                  <Collapsible.Trigger>
                    {#snippet child({ props }: { props: Record<string, unknown> })}
                      <Item variant="ghost" class="justify-between" {...props}>
                        <div class="flex items-center gap-2">
                          <Clock class="h-4 w-4 text-muted-foreground" />
                          <span class="font-medium">{formatLongDate(startOfDay(date))}</span>
                          <Badge variant="secondary" class="ml-2">
                            {instances.length}
                          </Badge>
                        </div>
                        <ChevronDown
                          class={cn(
                            "h-4 w-4 transition-transform",
                            isExpanded(date) && "rotate-180"
                          )}
                        />
                      </Item>
                    {/snippet}
                  </Collapsible.Trigger>
                  <Collapsible.Content class="border-t p-3 space-y-2">
                    {#each instances as instance (instance.id)}
                      <div class="flex items-center justify-between p-3 rounded-lg bg-muted/30">
                        <div class="flex items-center gap-3">
                          <Check class="h-4 w-4 text-success" />
                          <div>
                            <div class="font-medium">
                              {instance.definitionName}
                            </div>
                            <div class="text-sm text-muted-foreground">
                              Duration: {formatAge(instance.ageHours ?? 0)} ·
                              {
                                completionReasonLabels[
                                  instance.completionReason ?? CompletionReason.Completed
                                ]
                              }
                              {#if instance.completionNotes}
                                · {instance.completionNotes}
                              {/if}
                            </div>
                          </div>
                        </div>
                        <div class="text-sm text-muted-foreground">
                          {formatDate(instance.completedAt ?? instance.startedAt)}
                        </div>
                      </div>
                    {/each}
                  </Collapsible.Content>
                </Collapsible.Root>
              {/each}
            </div>
          {/if}
        </svelte:boundary>
      </CardContent>
    </Card>
  </div>
</div>

<NotificationDialogs {actions} />
