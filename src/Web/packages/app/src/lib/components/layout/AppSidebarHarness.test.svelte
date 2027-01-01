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
    open = true,
  }: {
    user?: AuthUser | null;
    isGuestSession?: boolean;
    currentSlug?: string | null;
    baseDomain?: string | null;
    tenantTargets?: TenantSwitcherTarget[];
    open?: boolean;
  } = $props();

  // The glucose widget reads the store from context.
  const store = createTestRealtimeStore();
  store.entries = [30, 20, 10].map((minutesAgo, i) => ({
    _id: `reading-${i}`,
    type: "sgv",
    mills: Date.now() - minutesAgo * 60_000,
    sgv: 110 + i * 10,
  }));
</script>

<Sidebar.Provider {open}>
  <AppSidebar {user} {isGuestSession} {currentSlug} {baseDomain} {tenantTargets} />
</Sidebar.Provider>
