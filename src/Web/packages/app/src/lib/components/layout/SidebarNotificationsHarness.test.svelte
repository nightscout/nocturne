<script lang="ts">
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { InAppNotificationDto } from "@nocturne/api-client";
  import SidebarNotifications from "./SidebarNotifications.svelte";

  let {
    notifications,
    observe,
  }: {
    notifications: InAppNotificationDto[];
    observe?: (store: ReturnType<typeof createTestRealtimeStore>) => void;
  } = $props();

  // The notifications are set on the store directly.
  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  store.inAppNotifications = notifications;
  // svelte-ignore state_referenced_locally
  observe?.(store);
</script>

<SidebarNotifications />
