<script lang="ts">
  import { createTestRealtimeStore } from "#lib/test-stubs/test-realtime-store.js";
  import type { RealtimeStore } from "#lib/stores/realtime-store.svelte.js";
  import ChartEntryActions from "./ChartEntryActions.svelte";
  import type { EntryRef } from "./engine/nearby-entries";
  import type { PointInspection } from "./engine/point-inspection.svelte";

  interface Props {
    inspection?: PointInspection;
    findNearby: (time: Date) => EntryRef[];
    onready: (editRecord: (id: string) => Promise<void>) => void;
    onstore?: (store: RealtimeStore) => void;
  }

  let { inspection, findNearby, onready, onstore }: Props = $props();

  const store = createTestRealtimeStore();
  // svelte-ignore state_referenced_locally
  onstore?.(store);

  let actions: ChartEntryActions | undefined = $state();
  $effect(() => {
    if (actions) onready((id) => actions!.editRecord(id));
  });
</script>

<ChartEntryActions bind:this={actions} {inspection} {findNearby} />
