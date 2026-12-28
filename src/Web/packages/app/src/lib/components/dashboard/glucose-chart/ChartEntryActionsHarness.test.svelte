<script lang="ts">
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import type { EntryRecord } from "#lib/constants/entry-categories.js";
  import ChartEntryActions from "./ChartEntryActions.svelte";
  import type { PointInspection } from "./engine/point-inspection.svelte";

  interface Props {
    inspection?: PointInspection;
    findNearby: (time: Date) => EntryRecord[];
    onready: (editTreatment: (treatmentId: string) => Promise<void>) => void;
    onstore?: (store: RealtimeStore) => void;
  }

  let { inspection, findNearby, onready, onstore }: Props = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore?.(store);

  let actions: ChartEntryActions | undefined = $state();
  $effect(() => {
    if (actions) onready((id) => actions!.editTreatment(id));
  });
</script>

<ChartEntryActions bind:this={actions} {inspection} {findNearby} />
