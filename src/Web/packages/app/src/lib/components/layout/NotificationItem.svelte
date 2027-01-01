<script lang="ts">
  import { page } from "$app/state";
  import { Button } from "#lib/components/ui/button/index.js";
  import { cn } from "#lib/utils/index.js";
  import { chartFormat, formatLongDate, relativeAge } from "#lib/utils/formatting.js";
  import {
    InAppNotificationType,
    type InAppNotificationDto,
    MissingTherapySetting,
    NotificationLabel,
    type NotificationActionDto,
  } from "@nocturne/api-client";
  import { loudLevel, SEVERITY_STYLES } from "#lib/utils/severity-style.js";
  import { isStringEnumMember } from "#lib/utils/type-guards.js";
  import ForecastOffNote from "#lib/components/shared/ForecastOffNote.svelte";
  import { resolveNotificationIcon } from "#lib/utils/notification-icons.js";
  import {
    isExternalNotice,
    notificationActionLabel,
    notificationSubtitle,
    notificationTitle,
  } from "#lib/utils/notification-labels.svelte.js";
  import { channelNoticeSubtitle } from "#lib/components/alerts/channelState.svelte.js";
  import { notificationActionPlan } from "./notification-destinations.js";
  import AlertMetBy from "#lib/components/alerts/AlertMetBy.svelte";
  import { metPointsOf } from "#lib/components/alerts/metByText.svelte.js";
  import {
    fallbackFailedText,
    relayFallbackText,
    relayHoldText,
  } from "#lib/components/alerts/relayText.svelte.js";
  import type { ProfileManagerReader } from "#lib/utils/missing-therapy-setting.svelte.js";
  import InstallTiming from "#lib/components/notifications/InstallTiming.svelte";
  import InstanceKeyChanged from "#lib/components/notifications/InstanceKeyChanged.svelte";
  import { plural } from "#lib/utils/plural.js";

  interface Props {
    notification: InAppNotificationDto;
    /**
     * A button that opens a page is a link to it, so a host that opens the page itself prevents the
     * default of `event`.
     */
    onAction?: (action: NotificationActionDto, event: MouseEvent) => void;
    /** For the notice that a forecast is off; the browser extension has none to give. */
    profileManager?: ProfileManagerReader;
  }

  let { notification, onAction, profileManager }: Props = $props();

  // Get button variant based on action variant string
  function getButtonVariant(
    variant: string | undefined
  ): "default" | "secondary" | "outline" | "ghost" | "destructive" {
    switch (variant) {
      case "primary":
      case "default":
        return "default";
      case "secondary":
        return "secondary";
      case "destructive":
        return "destructive";
      case "ghost":
        return "ghost";
      default:
        return "outline";
    }
  }

  const Icon = $derived(resolveNotificationIcon(notification.icon, notification.category));
  const urgencyClasses = $derived(SEVERITY_STYLES[loudLevel(notification.urgency)].tint);
  const isRead = $derived(notification.readAt != null);
  const channelNotice = $derived(
    notification.type === InAppNotificationType.AlertChannelNotSending
  );
  const subtitle = $derived(
    (channelNotice ? channelNoticeSubtitle(notification.metadata) : null) ??
      notificationSubtitle(notification, chartFormat(), page.data.effectivePermissions)
  );
  const forecastOffSetting = $derived.by(() => {
    const setting = notification.metadata?.["missingSetting"]?.toString();
    return notification.subtitle === NotificationLabel.AlertForecastOffSubtitle &&
      isStringEnumMember(MissingTherapySetting, setting)
      ? setting
      : undefined;
  });
  const staffWaiting = $derived(notification.type === InAppNotificationType.TeamStaffWaiting);
  const staffJoined = $derived(notification.type === InAppNotificationType.TeamStaffJoined);
  const staffTeam = $derived(notification.metadata?.["team"]?.toString());
  const staffCount = $derived(Number(notification.metadata?.["count"]) || 0);
  const external = $derived(isExternalNotice(notification));
  const senderName = $derived(notification.metadata?.["senderName"]?.toString());
  const relayStopsOn = $derived.by(() => {
    const until = notification.metadata?.["GraceUntil"]?.toString();
    return until ? formatLongDate(until) : undefined;
  });
  const relayEnded = $derived(notification.metadata?.["Ended"]?.toString() === "true");
  const relayServerAdmin = $derived(notification.metadata?.["ServerAdmin"]?.toString() === "true");
  const relayRestored = $derived(notification.metadata?.["Restored"]?.toString() === "true");
  const relayConnectCode = $derived(notification.metadata?.["connectCode"]?.toString());
  const relayChannels = $derived.by(() => {
    const channels = notification.metadata?.["Channels"];
    return Array.isArray(channels) ? channels : [];
  });
</script>

<div class={cn("flex items-start gap-3 border-b p-3", urgencyClasses, isRead && "opacity-60")}>
  <div class="shrink-0 mt-0.5 relative">
    <Icon class="h-4 w-4" />
    {#if !isRead}
      <span
        class="absolute -left-1.5 top-0.5 h-2 w-2 rounded-full bg-primary forced-colors:bg-system-text"
        aria-label="Unread"
      ></span>
    {/if}
  </div>
  <div class="flex-1 min-w-0">
    <div class="flex items-center justify-between gap-2">
      <span class={cn("text-sm truncate", isRead ? "font-normal" : "font-semibold")}>
        {notificationTitle(notification, chartFormat())}
      </span>
      <span class="text-xs opacity-75 whitespace-nowrap">
        {relativeAge(notification.createdAt)}
      </span>
    </div>
    {#if external}
      {#if senderName}
        <p class="text-xs mt-0.5 opacity-75">
          {#if notification.type === InAppNotificationType.ExternalApp}
            From {senderName} · connected app
          {:else}
            From {senderName}
          {/if}
        </p>
      {/if}
      {#if notification.subtitle}
        <p class="text-xs mt-0.5 whitespace-pre-line break-words">{notification.subtitle}</p>
      {/if}
    {:else if notification.type === InAppNotificationType.SystemUpdateAvailable}
      <p class="text-xs mt-0.5 opacity-75">
        <InstallTiming
          mode={notification.metadata?.["AutoUpdateMode"]?.toString()}
          nextCheckAt={notification.metadata?.["NextCheckAt"]?.toString()}
          checkIntervalSeconds={Number(notification.metadata?.["CheckIntervalSeconds"]) || null}
        />
      </p>
    {:else if notification.type === InAppNotificationType.SystemReleaseInstalled}
      <p class="text-xs mt-0.5 opacity-75">See what changed in this version.</p>
    {:else if notification.type === InAppNotificationType.SystemRelayEnding}
      <p class="text-xs mt-0.5 opacity-75">
        {#if relayEnded}
          The relay plan is not paid. Alerts that go through Nocturne Relay are not sent.
        {:else if relayStopsOn}
          The relay plan is not paid. Stop date for alerts that go through Nocturne Relay:
          {relayStopsOn}.
        {:else}
          A payment for the relay plan failed. If the plan stays unpaid, alerts that go through
          Nocturne Relay stop.
        {/if}
        {#if relayServerAdmin}
          Pay for the plan in your Nocturne account.
        {:else}
          Tell the admin of this server.
        {/if}
      </p>
    {:else if notification.type === InAppNotificationType.SystemRelayOutage}
      <p class="text-xs mt-0.5 opacity-75">
        {#if relayRestored}
          Alerts go through Nocturne Relay again.
        {:else}
          {relayHoldText(
            notification.metadata?.["Hold"]?.toString(),
            notification.metadata?.["Since"]?.toString()
          )}
          {relayFallbackText(relayChannels)}
        {/if}
      </p>
    {:else if notification.type === InAppNotificationType.SystemFallbackFailed}
      <p class="text-xs mt-0.5 opacity-75">
        {fallbackFailedText(
          notification.metadata?.["channelType"]?.toString(),
          notification.metadata?.["destination"]?.toString()
        )}
      </p>
    {:else if notification.type === InAppNotificationType.SystemRelayDiscordNotLinked}
      <p class="text-xs mt-0.5 opacity-75">
        Nocturne Relay has no link for your Discord account, so your Discord alerts go to the
        fallback channels.
        {#if relayConnectCode}
          To link it again, run <code>/connect {relayConnectCode}</code> in Discord.
        {:else}
          To link it again, run <code>/connect</code> in Discord.
        {/if}
      </p>
    {:else if
      notification.type === InAppNotificationType.SystemInstanceKeyChanged ||
      notification.type === InAppNotificationType.SystemInstanceKeyChangedPlatform
    }
      <div class="text-xs mt-0.5 opacity-75 space-y-0.5">
        <InstanceKeyChanged
          metadata={notification.metadata}
          platform={notification.type === InAppNotificationType.SystemInstanceKeyChangedPlatform}
        />
      </div>
    {:else if staffWaiting && staffTeam && staffCount > 0}
      <p class="text-xs mt-0.5 opacity-75">
        Team {staffTeam}:
        {plural(staffCount, [
          "# staff member is waiting for your approval.",
          "# staff members are waiting for your approval.",
        ])}
        They cannot see this site's data until an owner approves them.
      </p>
    {:else if staffJoined && staffTeam}
      <p class="text-xs mt-0.5 opacity-75">
        The team {staffTeam} has new staff who can now see this site's data.
      </p>
    {:else if forecastOffSetting}
      <div class="text-xs mt-0.5 opacity-75">
        <p>This rule uses the glucose forecast.</p>
        <ForecastOffNote setting={forecastOffSetting} {profileManager} />
      </div>
    {:else if notification.subtitle}
      <p class="text-xs mt-0.5 opacity-75 whitespace-pre-line break-words">
        {subtitle}
      </p>
    {/if}
    {#if notification.type === InAppNotificationType.AlertFiring}
      <AlertMetBy
        points={metPointsOf(notification.metadata?.["metBy"])}
        class="mt-0.5 opacity-75"
      />
    {/if}
    {#if notification.actions && notification.actions.length > 0}
      <div class="flex items-center gap-2 mt-2 flex-wrap">
        {#each notification.actions as action (action.actionId)}
          {@const { opens, then } = notificationActionPlan(notification, action)}
          {@const href = opens && opens.kind !== "dialog" ? opens.href : undefined}
          {#if href || then !== "archive"}
            <Button
              variant={getButtonVariant(action.variant)}
              size="sm"
              {href}
              target={opens?.kind === "link" ? "_blank" : undefined}
              rel={opens?.kind === "link" ? "noopener noreferrer" : undefined}
              onclick={(event: MouseEvent) => onAction?.(action, event)}
            >
              {notificationActionLabel(notification, action)}
            </Button>
          {/if}
        {/each}
      </div>
    {/if}
  </div>
</div>
