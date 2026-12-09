<script lang="ts">
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { InAppNotificationDto } from "@nocturne/api-client";
  import SidebarNotifications from "./SidebarNotifications.svelte";

  let { notifications }: { notifications: InAppNotificationDto[] } = $props();

  // Never initialized, so no socket opens; the notifications are set on it directly.
  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  store.inAppNotifications = notifications;
</script>

<SidebarNotifications />
