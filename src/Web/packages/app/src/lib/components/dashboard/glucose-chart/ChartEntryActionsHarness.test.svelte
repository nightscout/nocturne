<script lang="ts">
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import ChartEntryActions from "./ChartEntryActions.svelte";
  import type { PointInspection } from "./engine/point-inspection.svelte";

  interface Props {
    inspection: PointInspection;
    findNearby: (time: Date) => EntryRecord[];
    onready: (editTreatment: (treatmentId: string) => Promise<void>) => void;
  }

  let { inspection, findNearby, onready }: Props = $props();

  createTestRealtimeStore();

  let actions: ChartEntryActions | undefined = $state();
  $effect(() => {
    if (actions) onready((id) => actions!.editTreatment(id));
  });
</script>

<ChartEntryActions bind:this={actions} {inspection} {findNearby} />
