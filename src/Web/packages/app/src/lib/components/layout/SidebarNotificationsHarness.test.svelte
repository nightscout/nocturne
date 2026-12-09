<script lang="ts">
  import { createRealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import { createTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";
  import type { InAppNotificationDto } from "@nocturne/api-client";
  import SidebarNotifications from "./SidebarNotifications.svelte";

  let {
    notifications,
    waiting,
  }: {
    notifications: InAppNotificationDto[];
    /** A deferred announcement in the shell's takeover queue, with what its tray entry calls. */
    waiting?: { open: () => void; dismiss: () => void };
  } = $props();

  // Never initialized, so no socket opens; the notifications are set on it directly.
  const store = createRealtimeStore({
    url: "",
    reconnectAttempts: 0,
    reconnectDelay: 0,
    maxReconnectDelay: 0,
    pingTimeout: 0,
    pingInterval: 0,
  });
  // svelte-ignore state_referenced_locally
  store.inAppNotifications = notifications;

  let dismissed = $state(false);
  // svelte-ignore state_referenced_locally
  if (waiting) {
    createTakeoverQueue({ onboardingComplete: () => true }).request({
      id: "wrapped",
      wants: () => !dismissed,
      offer: () => ({
        title: "Your year in review is ready",
        description: "See what went well in 2026.",
        open: waiting.open,
        dismiss: () => {
          dismissed = true;
          waiting.dismiss();
        },
      }),
    });
  }
</script>

<SidebarNotifications />
