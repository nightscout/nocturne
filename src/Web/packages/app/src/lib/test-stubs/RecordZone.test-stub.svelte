<script lang="ts" generics="Props extends Record<string, unknown>">
  // Mounts a component as a page that names the zone of its records does, under a realtime store.
  import type { Component } from "svelte";
  import { setRecordZone } from "#lib/hooks/record-zone.svelte.js";
  import { createTestRealtimeStore } from "./test-realtime-store.js";

  let {
    component: Subject,
    given,
    zone,
  }: { component: Component<Props>; given: Props; zone?: string } = $props();

  createTestRealtimeStore();
  setRecordZone(() => zone);
</script>

<Subject {...given} />
