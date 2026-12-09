<script lang="ts">
  import * as Sidebar from "#lib/components/ui/sidebar/index.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import AppSidebar from "./AppSidebar.svelte";
  import type { AuthUser } from "#lib/stores/auth-store.svelte.js";
  import type { TenantSwitcherTarget } from "#lib/utils/tenant-host.js";

  const {
    user = null,
    isGuestSession = false,
    currentSlug = null,
    baseDomain = null,
    tenantTargets = [],
  }: {
    user?: AuthUser | null;
    isGuestSession?: boolean;
    currentSlug?: string | null;
    baseDomain?: string | null;
    tenantTargets?: TenantSwitcherTarget[];
  } = $props();

  // The glucose widget reads the store from context. Never initialized, so no socket opens.
  const store = createTestRealtimeStore();
  store.chartThresholds = { glucoseYMax: 400 };
</script>

<Sidebar.Provider>
  <AppSidebar {user} {isGuestSession} {currentSlug} {baseDomain} {tenantTargets} />
</Sidebar.Provider>
