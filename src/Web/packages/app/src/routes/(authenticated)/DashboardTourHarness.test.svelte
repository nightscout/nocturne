<!--
  The dashboard page under the shell's coach-mark provider, with the realtime store's starting read
  controlled by the test.
-->
<script lang="ts">
  import type { ComponentProps } from "svelte";
  import type { Entry } from "@nocturne/api-client";
  import { CoachMarkProvider, getCoachMarkContext, type CoachMarkAdapter } from "@nocturne/coach";
  import "@nocturne/coach/theme.css";
  import { coachLabels } from "#lib/coach-marks/copy.svelte.js";
  import { ONBOARDING_CORE_GATE, sequences } from "#lib/coach-marks/sequences.js";
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import Page from "./+page.svelte";

  const {
    data,
    currentReadingLoaded,
    readings = [],
  }: {
    data: ComponentProps<typeof Page>["data"];
    /** Whether the realtime store's starting read has landed. */
    currentReadingLoaded: boolean;
    /** The readings the realtime store holds: none on a new site. */
    readings?: Entry[];
  } = $props();

  const realtimeStore = createTestRealtimeStore();
  realtimeStore.readsLiveData = () => data.canViewRealtimeData;
  $effect.pre(() => {
    realtimeStore.currentReadingLoaded = currentReadingLoaded;
    realtimeStore.entries = readings;
  });

  const adapter: CoachMarkAdapter = {
    fetchAll: async () => [],
    update: async () => {},
    deleteAll: async () => {},
  };
</script>

{#snippet probe()}
  {@const ctx = getCoachMarkContext()}
  <output data-testid="active-key">{ctx.activeKey ?? "none"}</output>
{/snippet}

<CoachMarkProvider
  {adapter}
  labels={coachLabels()}
  {sequences}
  audience="member"
  gates={{ [ONBOARDING_CORE_GATE]: true }}
>
  {@render probe()}
  <Page {data} />
</CoachMarkProvider>
