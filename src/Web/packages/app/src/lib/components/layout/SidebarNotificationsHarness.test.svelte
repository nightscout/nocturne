<script lang="ts">
  import { createTestRealtimeStore, setListRead } from "#lib/test-stubs/test-realtime-store.js";
  import { createTakeoverQueue } from "#lib/takeovers/takeover-queue.svelte.js";
  import type { InAppNotificationDto } from "@nocturne/api-client";
  import SidebarNotifications from "./SidebarNotifications.svelte";

  let {
    notifications,
    waiting,
    observe,
    failed = false,
  }: {
    notifications: InAppNotificationDto[];
    /** The first read of the notifications failed. */
    failed?: boolean;
    /** A deferred announcement in the shell's takeover queue, with what its tray entry calls. */
    waiting?: { open: () => void; dismiss: () => void };
    observe?: (store: ReturnType<typeof createTestRealtimeStore>) => void;
  } = $props();

  // The notifications are set on the store directly.
  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  store.inAppNotifications = notifications;
  // svelte-ignore state_referenced_locally
  setListRead(store, "notifications", failed ? "failed" : "loaded");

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
  // svelte-ignore state_referenced_locally
  observe?.(store);
</script>

<SidebarNotifications />
